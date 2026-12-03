using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using KönyvTár.Services;

namespace KönyvTár.Services.Api;

internal sealed class OfflineSyncCoordinator
{
    private readonly ApiClient _client;
    private readonly OfflineStore _store = OfflineStore.Instance;

    public OfflineSyncCoordinator(ApiClient client) => _client = client;

    public async Task<ApiSyncResult?> ExecuteOrQueueAsync(
        string userId, string commandId, string type, string? target,
        long? expectedVersion, object payload, string? localId = null)
    {
        if (OfflineStatus.IsOffline)
        {
            await _store.QueueAsync(userId, type, target, expectedVersion, payload, localId, commandId);
            return null;
        }

        var apiTarget = target;
        if (target is not null)
        {
            var mappedTarget = await _store.ResolveIdAsync(userId, target);
            if (mappedTarget is not null)
                apiTarget = mappedTarget;
            else if (target.StartsWith("offline:", StringComparison.Ordinal))
            {
                OfflineStatus.SetOffline(true);
                await _store.QueueAsync(userId, type, target, expectedVersion, payload, localId, commandId);
                return null;
            }
        }

        try
        {
            var result = await _client.SyncCommandAsync(commandId, type, apiTarget, expectedVersion, payload);
            if (!result.Success)
                throw new ApiException(SyncFailureMessage(result));
            return result;
        }
        catch (ApiException exception) when (exception.IsNetworkFailure)
        {
            OfflineStatus.SetOffline(true);
            await _store.QueueAsync(userId, type, target, expectedVersion, payload, localId, commandId, coalesce: false);
            return null;
        }
    }

    public async Task<bool> SyncPendingAsync(string userId)
    {
        var processedCommands = false;
        while (true)
        {
            var pending = await _store.PendingAsync(userId);
            if (pending.Count == 0)
                break;
            processedCommands = true;
            var command = pending[0];
            try
            {
                var payload = JsonNode.Parse(command.Payload)?.AsObject() ?? new JsonObject();
                if (payload.Remove("author_name", out var authorName) && authorName?.GetValue<string>() is { } author)
                    payload["author_id"] = await ResolveAuthorIdAsync(author);
                if (payload.Remove("publisher_name", out var publisherName) && publisherName?.GetValue<string>() is { } publisher)
                    payload["publisher_id"] = await ResolvePublisherIdAsync(publisher);

                var target = command.Target is null
                    ? null
                    : await _store.ResolveIdAsync(userId, command.Target) ?? command.Target;

                var result = await _client.SyncCommandAsync(
                    command.CommandId, command.Type, target, command.ExpectedVersion, payload);
                if (!result.Success)
                {
                    // shortcut: conflicts stay queued and block later commands, add a resolution flow when users need to edit them.
                    OfflineStatus.SetOffline(true);
                    return false;
                }

                if (command.LocalId is not null &&
                    result.Result.TryGetProperty("data", out var created) &&
                    created.TryGetProperty("id", out var remoteId) &&
                    remoteId.GetString() is { Length: > 0 } id)
                    await _store.MapIdAsync(userId, command.LocalId, id);

                if (result.Result.TryGetProperty("data", out var changed) &&
                    changed.TryGetProperty("sync_version", out var version) &&
                    version.TryGetInt64(out var newVersion) && (command.LocalId ?? command.Target) is { } versionTarget)
                    await _store.UpdateExpectedVersionAsync(userId, versionTarget, newVersion);

                var renamedTargetField = command.Type switch
                {
                    "book.update" => "isbn",
                    "copy.update" => "inventory_code",
                    _ => null,
                };
                if (renamedTargetField is not null && command.Target is not null &&
                    result.Result.TryGetProperty("data", out changed) &&
                    changed.TryGetProperty(renamedTargetField, out var renamed) &&
                    renamed.GetString() is { Length: > 0 } newTarget && newTarget != command.Target)
                {
                    await _store.MapIdAsync(userId, command.Target, newTarget);
                    await _store.RemapPendingTargetAsync(userId, command.Type, command.Target, newTarget, command.Sequence);
                }

                await _store.RemovePendingAsync(command.Sequence);
            }
            catch (ApiException exception) when (exception.IsNetworkFailure)
            {
                OfflineStatus.SetOffline(true);
                return false;
            }
            catch (ApiException)
            {
                OfflineStatus.SetOffline(true);
                return false;
            }
        }

        if (processedCommands)
            OfflineStatus.SetOffline(false);
        return true;
    }

    private async Task<string> ResolveAuthorIdAsync(string name)
    {
        var results = await _client.GetAllAsync<ApiAuthorDto>($"authors?search={Uri.EscapeDataString(name)}");
        var match = results.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match?.Id is { Length: > 0 } id)
            return id;
        var created = await _client.PostAsync<ApiAuthorDto>("authors", new Dictionary<string, object?> { ["name"] = name.Trim() });
        return created.Id ?? throw new ApiException("A szerző létrehozása után nem érkezett azonosító.");
    }

    private async Task<string> ResolvePublisherIdAsync(string name)
    {
        var results = await _client.GetAllAsync<ApiPublisherDto>($"publishers?search={Uri.EscapeDataString(name)}");
        var match = results.FirstOrDefault(x => string.Equals(x.Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match?.Id is { Length: > 0 } id)
            return id;
        var created = await _client.PostAsync<ApiPublisherDto>("publishers", new Dictionary<string, object?> { ["name"] = name.Trim() });
        return created.Id ?? throw new ApiException("A kiadó létrehozása után nem érkezett azonosító.");
    }

    private static string SyncFailureMessage(ApiSyncResult result)
    {
        if (result.Result.TryGetProperty("errors", out var errors))
            return errors.ToString();
        return result.Result.TryGetProperty("error", out var error)
            ? $"A szinkronizálás nem sikerült: {error.GetString()}"
            : $"A szinkronizálás nem sikerült ({result.Status}).";
    }
}
