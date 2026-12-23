using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using RServer.Web.Services;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;

namespace RServer.Web.Pages.Admin;

[Authorize(Policy = "WikiAdmin")]
public sealed class SyncModel : WikiPageModelBase
{
    private readonly IWikiSyncService _syncService;
    private readonly ISyncableWikiRepository? _syncableRepo;
    private readonly WikiOptions _options;

    public SyncModel(
        IWikiSyncService syncService,
        IOptions<WikiOptions> options,
        ISearchIndexService searchIndex,
        ISyncableWikiRepository? syncableRepo = null)
        : base(searchIndex)
    {
        _syncService = syncService;
        _options = options.Value;
        _syncableRepo = syncableRepo;
    }

    public bool IsOfflineMode => _options.IsOfflineSqliteMode && _syncableRepo is not null;
    public OfflineSyncStatus? OfflineStatus { get; private set; }
    public ZipImportResult? ImportResult { get; private set; }
    public SyncPreviewResult? Preview { get; private set; }
    public SyncApplySummary? ApplySummary { get; private set; }

    public string? StatusMessage { get; private set; }
    public string? ErrorMessage { get; private set; }

    [BindProperty] public IFormFile? ZipFile { get; set; }
    [BindProperty] public bool CleanReplace { get; set; }
    [BindProperty] public string PreviewId { get; set; } = string.Empty;
    [BindProperty] public List<string> ApplySlugs { get; set; } = [];
    [BindProperty] public List<string> DeleteSlugs { get; set; } = [];
    [BindProperty] public List<string> ApplyAttachmentIds { get; set; } = [];
    [BindProperty] public List<string> DeleteAttachmentIds { get; set; } = [];
    [BindProperty] public string? DriveAccessToken { get; set; }

    public async Task OnGetAsync(string? previewId = null, CancellationToken ct = default)
    {
        await LoadPageStateAsync(ct);
        if (!IsOfflineMode && !string.IsNullOrWhiteSpace(previewId))
        {
            Preview = _syncService.GetCachedPreview(previewId, User.GetUid());
        }
    }

    public async Task<IActionResult> OnPostImportZipAsync(CancellationToken ct)
    {
        if (!IsOfflineMode)
        {
            ErrorMessage = "ZIP snapshot import is only available when running the local offline copy.";
            await LoadPageStateAsync(ct);
            return Page();
        }

        if (ZipFile is null || ZipFile.Length == 0)
        {
            ErrorMessage = "Please select a downloaded wiki ZIP file to import.";
            await LoadPageStateAsync(ct);
            return Page();
        }

        try
        {
            await using var stream = ZipFile.OpenReadStream();
            ImportResult = await _syncService.ImportZipIntoLocalAsync(stream, CleanReplace, ct);
            StatusMessage = $"Imported {ImportResult.ImportedPages} page(s), {ImportResult.ImportedRevisions} revision(s), and {ImportResult.ImportedAttachments} attachment(s)."
                + (ImportResult.PreservedDirtyPages > 0 ? $" Preserved {ImportResult.PreservedDirtyPages} unsynced local edit(s)." : string.Empty);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Import failed: {ex.Message}";
        }

        await LoadPageStateAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostMarkCleanAsync(CancellationToken ct)
    {
        if (IsOfflineMode && _syncableRepo is not null)
        {
            await _syncableRepo.MarkAllCleanAsync(ct);
            StatusMessage = "Marked all local offline changes as synced.";
        }

        await LoadPageStateAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostPreviewAsync(CancellationToken ct)
    {
        if (IsOfflineMode)
        {
            ErrorMessage = "Upload offline changes on the live web wiki to sync back.";
            await LoadPageStateAsync(ct);
            return Page();
        }

        if (ZipFile is null || ZipFile.Length == 0)
        {
            ErrorMessage = "Please choose an Offline Changes ZIP or full Offline Website ZIP to preview.";
            await LoadPageStateAsync(ct);
            return Page();
        }

        try
        {
            await using var stream = ZipFile.OpenReadStream();
            Preview = await _syncService.BuildWebSyncPreviewAsync(stream, ZipFile.FileName, User.GetUid(), ct);
            if (Preview.Pages.Count == 0 && Preview.Attachments.Count == 0)
            {
                StatusMessage = "No page or attachment changes were found in the uploaded archive.";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not read sync archive: {ex.Message}";
        }

        await LoadPageStateAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostApplyAsync(CancellationToken ct)
    {
        if (IsOfflineMode)
        {
            ErrorMessage = "Sync apply is only available on the live web wiki.";
            await LoadPageStateAsync(ct);
            return Page();
        }

        if (string.IsNullOrWhiteSpace(PreviewId))
        {
            ErrorMessage = "Missing sync preview identifier. Please upload the ZIP archive again.";
            await LoadPageStateAsync(ct);
            return Page();
        }

        try
        {
            var selection = new SyncApplySelection(
                PreviewId: PreviewId,
                ApplySlugs: new HashSet<string>(ApplySlugs ?? [], StringComparer.OrdinalIgnoreCase),
                DeleteSlugs: new HashSet<string>(DeleteSlugs ?? [], StringComparer.OrdinalIgnoreCase),
                ApplyAttachmentIds: new HashSet<string>(ApplyAttachmentIds ?? [], StringComparer.OrdinalIgnoreCase),
                DeleteAttachmentIds: new HashSet<string>(DeleteAttachmentIds ?? [], StringComparer.OrdinalIgnoreCase));

            var driveToken = string.IsNullOrWhiteSpace(DriveAccessToken)
                ? Request.Headers["X-Drive-Access-Token"].ToString().Trim()
                : DriveAccessToken.Trim();

            ApplySummary = await _syncService.ApplyWebSyncAsync(
                selection,
                User.GetUid(),
                CurrentUserEmail,
                string.IsNullOrWhiteSpace(driveToken) ? null : driveToken,
                ct);

            StatusMessage = $"Sync applied: {ApplySummary.CreatedPages} created, {ApplySummary.UpdatedPages} updated, {ApplySummary.ConflictResolvedPages} conflict(s) resolved, {ApplySummary.DeletedPages} deleted, {ApplySummary.UploadedAttachments} file(s) uploaded.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Apply failed: {ex.Message}";
        }

        await LoadPageStateAsync(ct);
        return Page();
    }

    private async Task LoadPageStateAsync(CancellationToken ct)
    {
        await LoadSidebarAsync(ct);
        if (IsOfflineMode && _syncableRepo is not null)
        {
            OfflineStatus = await _syncableRepo.GetSyncStatusAsync(ct);
        }
    }
}
