using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KönyvTár.Models;
using KönyvTár.Services.Api;

namespace KönyvTár.Services;

public sealed class ApiLendingService : ILendingService
{
    private readonly ApiClient _client;
    private readonly OfflineSyncCoordinator _offlineSync;

    public ApiLendingService(ApiClient client)
    {
        _client = client;
        _offlineSync = new OfflineSyncCoordinator(client);
    }

    public async Task<IReadOnlyList<LendingRecord>> GetLendingsAsync(
        CancellationToken cancellationToken = default)
    {
        var userId = _client.CurrentUser?.Id;
        if (OfflineStatus.IsOffline && !string.IsNullOrWhiteSpace(userId) &&
            await OfflineStore.Instance.LoadAsync<List<LendingRecord>>(userId, "lendings") is { } cached)
            return cached;

        try
        {
            var lendings = await FetchLendingsAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(userId))
                await OfflineStore.Instance.SaveAsync(userId, "lendings", lendings);
            return lendings;
        }
        catch (ApiException exception) when (exception.IsNetworkFailure)
        {
            OfflineStatus.SetOffline(true);
            if (!string.IsNullOrWhiteSpace(userId) &&
                await OfflineStore.Instance.LoadAsync<List<LendingRecord>>(userId, "lendings") is { } offlineCache)
                return offlineCache;
            throw;
        }
    }

    private async Task<IReadOnlyList<LendingRecord>> FetchLendingsAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.Now;
        var lendings = await _client.GetAllAsync<ApiBorrowingDto>(
            "borrowings",
            cancellationToken);

        IReadOnlyList<ApiBookDto> books;
        try
        {
            books = await _client.GetAllAsync<ApiBookDto>("books", cancellationToken);
        }
        catch
        {
            books = Array.Empty<ApiBookDto>();
        }

        var booksByIsbn = books
            .Where(book => !string.IsNullOrWhiteSpace(book.Isbn))
            .GroupBy(book => book.Isbn!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        return lendings
            .Where(lending => !string.IsNullOrWhiteSpace(lending.Id))
            .Select(lending =>
            {
                var isbn = lending.BookCopy?.Isbn ?? lending.Book?.Isbn;
                booksByIsbn.TryGetValue(isbn ?? string.Empty, out var metadata);
                return ApiMapping.ToLending(lending, now, metadata);
            })
            .ToList();
    }

    public async Task<LendingRecord> CreateLendingAsync(
        LendingRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.User.Id))
            throw new ApiException("A kiválasztott olvasó nem azonosítható.");

        var localId = $"offline:{Guid.NewGuid():N}";
        var payload = new Dictionary<string, object?>
        {
            ["inventory_code"] = request.Book.InventoryCode,
            ["user_id"] = request.User.Id,
            ["borrowed_at"] = request.From.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["due_date"] = request.To.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["notify_by_email"] = true,
        };
        var result = await _offlineSync.ExecuteOrQueueAsync(
            _client.CurrentUser!.Id, Guid.NewGuid().ToString(), "borrowing.create", null, null, payload, localId);
        var dto = result is null ? null : DeserializeResult(result);
        var saved = dto is null
            ? new LendingRecord(localId, request.Book.InventoryCode, request.User.Name,
                request.Book.LibraryName ?? string.Empty, _client.CurrentUser.FullName,
                request.From, request.To, null, "Aktív", true,
                request.Book.Title, request.Book.Author, request.Book.Publisher)
            : ApiMapping.ToLending(dto, DateTimeOffset.Now) with
                { Title = request.Book.Title, Author = request.Book.Author, Publisher = request.Book.Publisher };
        await SaveLendingAsync(saved);
        return saved;
    }

    public async Task<LendingRecord> UpdateLendingAsync(
        LendingRecord lending,
        CancellationToken cancellationToken = default)
    {
        var result = await _offlineSync.ExecuteOrQueueAsync(
            _client.CurrentUser!.Id, Guid.NewGuid().ToString(), "borrowing.update", lending.Id,
            lending.SyncVersion,
            new Dictionary<string, object?>
            {
                ["due_date"] = lending.DueDate.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["notify_by_email"] = lending.NotifyByEmail,
            });
        var saved = result is null
            ? lending
            : ApiMapping.ToLending(DeserializeResult(result), DateTimeOffset.Now) with
                { Title = lending.Title, Author = lending.Author, Publisher = lending.Publisher };
        await SaveLendingAsync(saved);
        return saved;
    }

    public async Task<LendingRecord> ReturnLendingAsync(
        LendingRecord lending,
        CancellationToken cancellationToken = default)
    {
        var returnedAt = DateTimeOffset.Now.Date;
        var result = await _offlineSync.ExecuteOrQueueAsync(
            _client.CurrentUser!.Id, Guid.NewGuid().ToString(), "borrowing.return", lending.Id,
            lending.SyncVersion,
            new Dictionary<string, object?> { ["returned_at"] = returnedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        var saved = result is null
            ? lending with { ReturnedAt = returnedAt, Status = "Visszahozva" }
            : ApiMapping.ToLending(DeserializeResult(result), DateTimeOffset.Now) with
                { Title = lending.Title, Author = lending.Author, Publisher = lending.Publisher };
        await SaveLendingAsync(saved);
        return saved;
    }

    public async Task DeleteLendingAsync(
        string lendingId,
        CancellationToken cancellationToken = default)
    {
        var userId = _client.CurrentUser!.Id;
        if (lendingId.StartsWith("offline:", StringComparison.Ordinal))
        {
            var remoteId = await OfflineStore.Instance.ResolveIdAsync(userId, lendingId);
            if (remoteId is null)
                await OfflineStore.Instance.CancelLocalBorrowingAsync(userId, lendingId);
            else
            {
                var existing = (await OfflineStore.Instance.LoadAsync<List<LendingRecord>>(userId, "lendings"))?
                    .FirstOrDefault(x => x.Id == lendingId);
                await _offlineSync.ExecuteOrQueueAsync(
                    userId, Guid.NewGuid().ToString(), "borrowing.delete", lendingId, existing?.SyncVersion ?? 1,
                    new Dictionary<string, object?>());
            }
        }
        else
        {
            var lending = (await OfflineStore.Instance.LoadAsync<List<LendingRecord>>(userId, "lendings"))?
                .FirstOrDefault(x => x.Id == lendingId);
            await _offlineSync.ExecuteOrQueueAsync(
                userId, Guid.NewGuid().ToString(), "borrowing.delete", lendingId, lending?.SyncVersion ?? 1,
                new Dictionary<string, object?>());
        }

        var cached = await OfflineStore.Instance.LoadAsync<List<LendingRecord>>(userId, "lendings") ?? [];
        await OfflineStore.Instance.SaveAsync(userId, "lendings", cached.Where(x => x.Id != lendingId).ToList());
    }

    private ApiBorrowingDto DeserializeResult(ApiSyncResult result) =>
        _client.Deserialize<ApiBorrowingDto>(result.Result.GetProperty("data"))
        ?? throw new ApiException("A szinkronizálási válasz nem tartalmaz kölcsönzést.");

    private async Task SaveLendingAsync(LendingRecord lending)
    {
        var userId = _client.CurrentUser?.Id;
        if (string.IsNullOrWhiteSpace(userId))
            return;
        var cached = await OfflineStore.Instance.LoadAsync<List<LendingRecord>>(userId, "lendings") ?? [];
        var index = cached.FindIndex(x => x.Id == lending.Id);
        if (index >= 0)
            cached[index] = lending;
        else
            cached.Add(lending);
        await OfflineStore.Instance.SaveAsync(userId, "lendings", cached);
    }
}
