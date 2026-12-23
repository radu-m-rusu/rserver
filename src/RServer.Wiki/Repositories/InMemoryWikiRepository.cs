using System.Collections.Concurrent;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Services;

namespace RServer.Wiki.Repositories;

public sealed class InMemoryWikiRepository : IWikiRepository
{
    private readonly IMarkdownService _markdown;
    private readonly object _lock = new();
    private readonly Dictionary<string, WikiPage> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<WikiRevision>> _revisions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WikiAttachment> _attachments = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte[]> _attachmentData = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WikiUser> _users = new(StringComparer.OrdinalIgnoreCase);

    public InMemoryWikiRepository(IMarkdownService markdown)
    {
        _markdown = markdown;
    }

    public Task<WikiPage?> GetPageAsync(string slug, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_pages.TryGetValue(slug, out var page) && !page.IsDeleted)
                return Task.FromResult<WikiPage?>(Clone(page));
            return Task.FromResult<WikiPage?>(null);
        }
    }

    public Task<IReadOnlyList<WikiPage>> ListPagesAsync(bool includePrivate, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var list = _pages.Values
                .Where(p => !p.IsDeleted && (includePrivate || p.IsPublic))
                .OrderByDescending(p => p.UpdatedAt)
                .Select(Clone)
                .ToList();
            return Task.FromResult<IReadOnlyList<WikiPage>>(list);
        }
    }

    public Task<SavePageResult> SavePageAsync(SavePageRequest request, CancellationToken ct = default)
    {
        var slug = SlugNormalizer.Normalize(request.Slug);
        var now = DateTimeOffset.UtcNow;
        var hash = WikiPage.ComputeHash(request.Title, request.Content, request.IsPublic, request.Tags);
        var excerpt = _markdown.BuildExcerpt(request.Content);

        lock (_lock)
        {
            _pages.TryGetValue(slug, out var existing);
            var activeExisting = existing is { IsDeleted: false } ? existing : null;
            var currentVersion = existing?.CurrentVersion ?? 0;

            if (activeExisting is not null && request.ExpectedVersion >= 0 && request.ExpectedVersion != currentVersion)
            {
                return Task.FromResult(new SavePageResult(Clone(activeExisting), false, IsConflict: true, ActualVersion: currentVersion));
            }

            if (activeExisting is not null && activeExisting.ContentHash == hash)
            {
                return Task.FromResult(new SavePageResult(Clone(activeExisting), false));
            }

            var newVersion = currentVersion + 1;
            var page = new WikiPage
            {
                Slug = slug,
                Title = request.Title.Trim(),
                Content = request.Content,
                Excerpt = excerpt,
                IsPublic = request.IsPublic,
                Tags = [.. request.Tags],
                CurrentVersion = newVersion,
                ContentHash = hash,
                OwnerId = activeExisting?.OwnerId is { Length: > 0 } oid ? oid : request.ActorUid,
                CreatedAt = activeExisting?.CreatedAt ?? now,
                CreatedBy = activeExisting?.CreatedBy is { Length: > 0 } cb ? cb : request.ActorEmail,
                UpdatedAt = now,
                UpdatedBy = request.ActorEmail,
                IsDeleted = false
            };

            var revision = new WikiRevision
            {
                Version = newVersion,
                Title = page.Title,
                Content = page.Content,
                IsPublic = page.IsPublic,
                Tags = [.. page.Tags],
                ChangeSummary = string.IsNullOrWhiteSpace(request.ChangeSummary)
                    ? (newVersion == 1 ? "Initial version" : "Updated page")
                    : request.ChangeSummary.Trim(),
                RestoredFromVersion = null,
                ContentHash = hash,
                SizeBytes = System.Text.Encoding.UTF8.GetByteCount(page.Content),
                OwnerId = page.OwnerId,
                CreatedAt = now,
                CreatedBy = request.ActorEmail
            };

            _pages[slug] = page;
            if (!_revisions.TryGetValue(slug, out var revList))
            {
                revList = [];
                _revisions[slug] = revList;
            }
            revList.Add(revision);

            return Task.FromResult(new SavePageResult(Clone(page), true));
        }
    }

    public Task<bool> DeletePageAsync(string slug, string actorEmail, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_pages.TryGetValue(slug, out var page) || page.IsDeleted)
                return Task.FromResult(false);
            page.IsDeleted = true;
            page.UpdatedAt = DateTimeOffset.UtcNow;
            page.UpdatedBy = actorEmail;
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<WikiRevision>> ListRevisionsAsync(string slug, bool includePrivateRevisions, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_revisions.TryGetValue(slug, out var list))
                return Task.FromResult<IReadOnlyList<WikiRevision>>([]);

            var result = list
                .Where(r => includePrivateRevisions || r.IsPublic)
                .OrderByDescending(r => r.Version)
                .Select(CloneRev)
                .ToList();
            return Task.FromResult<IReadOnlyList<WikiRevision>>(result);
        }
    }

    public Task<WikiRevision?> GetRevisionAsync(string slug, int version, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_revisions.TryGetValue(slug, out var list))
                return Task.FromResult<WikiRevision?>(null);
            var rev = list.FirstOrDefault(r => r.Version == version);
            return Task.FromResult(rev is null ? null : CloneRev(rev));
        }
    }

    public Task<WikiPage?> RestoreRevisionAsync(string slug, int targetVersion, string actorUid, string actorEmail, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_pages.TryGetValue(slug, out var page) || !_revisions.TryGetValue(slug, out var list))
                return Task.FromResult<WikiPage?>(null);

            var target = list.FirstOrDefault(r => r.Version == targetVersion);
            if (target is null)
                return Task.FromResult<WikiPage?>(null);

            var now = DateTimeOffset.UtcNow;
            var newVersion = page.CurrentVersion + 1;
            var hash = WikiPage.ComputeHash(target.Title, target.Content, target.IsPublic, target.Tags);

            page.Title = target.Title;
            page.Content = target.Content;
            page.Excerpt = _markdown.BuildExcerpt(target.Content);
            page.IsPublic = target.IsPublic;
            page.Tags = [.. target.Tags];
            page.CurrentVersion = newVersion;
            page.ContentHash = hash;
            page.UpdatedAt = now;
            page.UpdatedBy = actorEmail;
            page.IsDeleted = false;

            list.Add(new WikiRevision
            {
                Version = newVersion,
                Title = page.Title,
                Content = page.Content,
                IsPublic = page.IsPublic,
                Tags = [.. page.Tags],
                ChangeSummary = $"Restored from v{targetVersion}",
                RestoredFromVersion = targetVersion,
                ContentHash = hash,
                SizeBytes = System.Text.Encoding.UTF8.GetByteCount(page.Content),
                OwnerId = page.OwnerId is { Length: > 0 } oid ? oid : actorUid,
                CreatedAt = now,
                CreatedBy = actorEmail
            });

            return Task.FromResult<WikiPage?>(Clone(page));
        }
    }

    public Task SaveAttachmentAsync(WikiAttachment attachment, byte[]? contentBytes, CancellationToken ct = default)
    {
        _attachments[attachment.Id] = attachment;
        if (contentBytes is not null)
            _attachmentData[attachment.Id] = contentBytes;
        return Task.CompletedTask;
    }

    public Task<WikiAttachment?> GetAttachmentAsync(string attachmentId, CancellationToken ct = default)
    {
        _attachments.TryGetValue(attachmentId, out var att);
        return Task.FromResult(att);
    }

    public Task<byte[]?> GetAttachmentBytesAsync(string attachmentId, CancellationToken ct = default)
    {
        _attachmentData.TryGetValue(attachmentId, out var data);
        return Task.FromResult(data);
    }

    public Task<IReadOnlyList<WikiAttachment>> ListAttachmentsForPageAsync(string pageSlug, CancellationToken ct = default)
    {
        var list = _attachments.Values
            .Where(a => string.Equals(a.PageSlug, pageSlug, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.UploadedAt)
            .ToList();
        return Task.FromResult<IReadOnlyList<WikiAttachment>>(list);
    }

    public Task<IReadOnlyList<WikiAttachment>> ListAllAttachmentsAsync(CancellationToken ct = default)
    {
        var list = _attachments.Values
            .OrderByDescending(a => a.UploadedAt)
            .ToList();
        return Task.FromResult<IReadOnlyList<WikiAttachment>>(list);
    }

    public Task<bool> DeleteAttachmentAsync(string attachmentId, CancellationToken ct = default)
    {
        _attachmentData.TryRemove(attachmentId, out _);
        return Task.FromResult(_attachments.TryRemove(attachmentId, out _));
    }

    public Task<WikiUser?> GetUserByUidAsync(string uid, CancellationToken ct = default)
    {
        _users.TryGetValue(uid, out var user);
        return Task.FromResult(user);
    }

    public Task<WikiUser?> GetUserByEmailAsync(string email, CancellationToken ct = default)
    {
        var user = _users.Values.FirstOrDefault(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(user);
    }

    public Task<IReadOnlyList<WikiUser>> ListUsersAsync(CancellationToken ct = default)
    {
        var list = _users.Values
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Task.FromResult<IReadOnlyList<WikiUser>>(list);
    }

    public Task UpsertUserAsync(WikiUser user, CancellationToken ct = default)
    {
        _users[user.Uid] = user;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteUserAsync(string uid, CancellationToken ct = default) =>
        Task.FromResult(_users.TryRemove(uid, out _));

    private static WikiPage Clone(WikiPage p) => new()
    {
        Slug = p.Slug,
        Title = p.Title,
        Content = p.Content,
        Excerpt = p.Excerpt,
        IsPublic = p.IsPublic,
        Tags = [.. p.Tags],
        CurrentVersion = p.CurrentVersion,
        ContentHash = p.ContentHash,
        OwnerId = p.OwnerId,
        CreatedAt = p.CreatedAt,
        CreatedBy = p.CreatedBy,
        UpdatedAt = p.UpdatedAt,
        UpdatedBy = p.UpdatedBy,
        IsDeleted = p.IsDeleted
    };

    private static WikiRevision CloneRev(WikiRevision r) => new()
    {
        Version = r.Version,
        Title = r.Title,
        Content = r.Content,
        IsPublic = r.IsPublic,
        Tags = [.. r.Tags],
        ChangeSummary = r.ChangeSummary,
        RestoredFromVersion = r.RestoredFromVersion,
        ContentHash = r.ContentHash,
        SizeBytes = r.SizeBytes,
        OwnerId = r.OwnerId,
        CreatedAt = r.CreatedAt,
        CreatedBy = r.CreatedBy
    };
}
