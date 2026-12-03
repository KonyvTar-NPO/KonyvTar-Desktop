using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KönyvTár.Models;
using KönyvTár.Services.Api;

namespace KönyvTár.Services;

public sealed class ApiBookService : IBookService
{
    private readonly ApiClient _client;
    private readonly OfflineSyncCoordinator _offlineSync;

    public ApiBookService(ApiClient client)
    {
        _client = client;
        _offlineSync = new OfflineSyncCoordinator(client);
    }

    public async Task<IReadOnlyList<Book>> GetBooksAsync(CancellationToken cancellationToken = default)
    {
        var userId = _client.CurrentUser?.Id;
        if (OfflineStatus.IsOffline && !string.IsNullOrWhiteSpace(userId) &&
            await OfflineStore.Instance.LoadAsync<List<Book>>(userId, "books") is { } cached)
            return cached;

        try
        {
            var books = await FetchBooksAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(userId))
                await OfflineStore.Instance.SaveAsync(userId, "books", books);
            return books;
        }
        catch (ApiException exception) when (exception.IsNetworkFailure)
        {
            OfflineStatus.SetOffline(true);
            if (!string.IsNullOrWhiteSpace(userId) &&
                await OfflineStore.Instance.LoadAsync<List<Book>>(userId, "books") is { } offlineCache)
                return offlineCache;
            throw;
        }
    }

    private async Task<IReadOnlyList<Book>> FetchBooksAsync(CancellationToken cancellationToken)
    {
        var booksTask = _client.GetAllAsync<ApiBookDto>("books", cancellationToken);
        var copiesTask = GetBookCopiesAsync(cancellationToken);

        await Task.WhenAll(booksTask, copiesTask);

        var metadataByIsbn = (await booksTask)
            .Where(book => !string.IsNullOrWhiteSpace(book.Isbn))
            .GroupBy(book => book.Isbn!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        return (await copiesTask)
            .Where(copy => !string.IsNullOrWhiteSpace(copy.InventoryCode))
            .Select(copy => ApiMapping.ToBook(
                copy,
                copy.Isbn is not null && metadataByIsbn.TryGetValue(copy.Isbn, out var metadata)
                    ? metadata
                    : null))
            .OrderBy(book => book.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(book => book.InventoryCode, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<Book> UpdateBookAsync(
        Book originalBook,
        Book updatedBook,
        CancellationToken cancellationToken = default)
    {
        var userId = _client.CurrentUser?.Id
            ?? throw new ApiException("A bejelentkezett felhasználó nem azonosítható.");
        var authorChanged = !string.Equals(
            originalBook.Author,
            updatedBook.Author,
            StringComparison.Ordinal);
        var publisherChanged = !string.Equals(
            originalBook.Publisher,
            updatedBook.Publisher,
            StringComparison.Ordinal);
        var isbnChanged = !string.Equals(
            originalBook.ISBN,
            updatedBook.ISBN,
            StringComparison.Ordinal);
        var titleChanged = !string.Equals(
            originalBook.Title,
            updatedBook.Title,
            StringComparison.Ordinal);

        var authorId = originalBook.AuthorId;
        var publisherId = originalBook.PublisherId;
        long bookVersion = originalBook.BookSyncVersion;
        long copyVersion = originalBook.CopySyncVersion;
        var bookQueued = false;
        var copyQueued = false;

        if (titleChanged || isbnChanged || authorChanged || publisherChanged)
        {
            if (string.IsNullOrWhiteSpace(originalBook.ISBN))
                throw new ApiException("A könyv ISBN-je hiányzik, ezért nem módosítható.");

            var payload = new Dictionary<string, object?>
            {
            };

            if (titleChanged)
                payload["title"] = updatedBook.Title.Trim();

            if (isbnChanged)
                payload["isbn"] = updatedBook.ISBN.Trim();

            if (authorChanged)
            {
                if (!OfflineStatus.IsOffline)
                {
                    try { authorId = await ResolveAuthorIdAsync(updatedBook.Author.Trim(), cancellationToken); }
                    catch (ApiException exception) when (exception.IsNetworkFailure) { OfflineStatus.SetOffline(true); }
                }
                payload[OfflineStatus.IsOffline ? "author_name" : "author_id"] =
                    OfflineStatus.IsOffline ? updatedBook.Author.Trim() : authorId;
            }

            if (publisherChanged)
            {
                if (!OfflineStatus.IsOffline)
                {
                    try { publisherId = await ResolvePublisherIdAsync(updatedBook.Publisher.Trim(), cancellationToken); }
                    catch (ApiException exception) when (exception.IsNetworkFailure) { OfflineStatus.SetOffline(true); }
                }
                payload[OfflineStatus.IsOffline ? "publisher_name" : "publisher_id"] =
                    OfflineStatus.IsOffline ? updatedBook.Publisher.Trim() : publisherId;
            }

            var result = await _offlineSync.ExecuteOrQueueAsync(
                userId,
                Guid.NewGuid().ToString(),
                "book.update",
                originalBook.BookOfflineKey ?? originalBook.ISBN,
                originalBook.BookSyncVersion,
                payload);
            bookQueued = result is null;
            if (result?.Result.TryGetProperty("data", out var bookData) == true &&
                bookData.TryGetProperty("sync_version", out var savedVersion) &&
                savedVersion.TryGetInt64(out var parsedBookVersion))
                bookVersion = parsedBookVersion;
        }

        if (!string.Equals(
                originalBook.InventoryCode,
                updatedBook.InventoryCode,
                StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(originalBook.InventoryCode))
                throw new ApiException("A példány leltári száma hiányzik, ezért nem módosítható.");

            var result = await _offlineSync.ExecuteOrQueueAsync(
                userId,
                Guid.NewGuid().ToString(),
                "copy.update",
                originalBook.CopyOfflineKey ?? originalBook.InventoryCode,
                originalBook.CopySyncVersion,
                new Dictionary<string, object?> { ["inventory_code"] = updatedBook.InventoryCode.Trim() });
            copyQueued = result is null;
            if (result?.Result.TryGetProperty("data", out var copyData) == true &&
                copyData.TryGetProperty("sync_version", out var savedVersion) &&
                savedVersion.TryGetInt64(out var parsedCopyVersion))
                copyVersion = parsedCopyVersion;
        }

        var savedBook = updatedBook with
        {
            Title = updatedBook.Title.Trim(),
            Author = updatedBook.Author.Trim(),
            Publisher = updatedBook.Publisher.Trim(),
            ISBN = updatedBook.ISBN.Trim(),
            InventoryCode = updatedBook.InventoryCode.Trim(),
            AuthorId = authorId,
            PublisherId = publisherId,
            BookSyncVersion = bookVersion,
            CopySyncVersion = copyVersion,
            BookOfflineKey = bookQueued ? originalBook.BookOfflineKey ?? originalBook.ISBN : updatedBook.ISBN.Trim(),
            CopyOfflineKey = copyQueued ? originalBook.CopyOfflineKey ?? originalBook.InventoryCode : updatedBook.InventoryCode.Trim(),
        };

        var books = await OfflineStore.Instance.LoadAsync<List<Book>>(userId, "books") ?? [];
        var index = books.FindIndex(book =>
            string.Equals(book.CopyOfflineKey ?? book.InventoryCode,
                originalBook.CopyOfflineKey ?? originalBook.InventoryCode, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            books[index] = savedBook;
            await OfflineStore.Instance.SaveAsync(userId, "books", books);
        }
        return savedBook;
    }

    private async Task<IReadOnlyList<ApiBookCopyDto>> GetBookCopiesAsync(
        CancellationToken cancellationToken)
    {
        if (!_client.IsLibrarian || _client.IsAdmin)
        {
            return await _client.GetAllAsync<ApiBookCopyDto>(
                "book-copies",
                cancellationToken);
        }

        var copies = new List<ApiBookCopyDto>();

        foreach (var library in _client.ManagedLibraries)
        {
            if (string.IsNullOrWhiteSpace(library.Id))
                continue;

            var libraryCopies = await _client.GetAllAsync<ApiBookCopyDto>(
                $"book-copies?library_id={Uri.EscapeDataString(library.Id)}",
                cancellationToken);

            copies.AddRange(libraryCopies);
        }

        return copies
            .Where(copy => !string.IsNullOrWhiteSpace(copy.InventoryCode))
            .GroupBy(copy => copy.InventoryCode!, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private async Task<string> ResolveAuthorIdAsync(
        string name,
        CancellationToken cancellationToken)
    {
        var authors = await _client.GetAllAsync<ApiAuthorDto>(
            $"authors?search={Uri.EscapeDataString(name)}",
            cancellationToken);

        var match = authors.FirstOrDefault(author =>
            string.Equals(author.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase));

        if (match?.Id is { Length: > 0 } matchId)
            return matchId;

        var created = await _client.PostAsync<ApiAuthorDto>(
            "authors",
            new Dictionary<string, object?> { ["name"] = name },
            cancellationToken);

        return created.Id
               ?? throw new ApiException("A szerző létrehozása után nem érkezett azonosító.");
    }

    private async Task<string> ResolvePublisherIdAsync(
        string name,
        CancellationToken cancellationToken)
    {
        var publishers = await _client.GetAllAsync<ApiPublisherDto>(
            $"publishers?search={Uri.EscapeDataString(name)}",
            cancellationToken);

        var match = publishers.FirstOrDefault(publisher =>
            string.Equals(publisher.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase));

        if (match?.Id is { Length: > 0 } matchId)
            return matchId;

        var created = await _client.PostAsync<ApiPublisherDto>(
            "publishers",
            new Dictionary<string, object?> { ["name"] = name },
            cancellationToken);

        return created.Id
               ?? throw new ApiException("A kiadó létrehozása után nem érkezett azonosító.");
    }
}
