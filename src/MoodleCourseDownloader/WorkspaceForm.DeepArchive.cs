using System.Globalization;
using System.Text.Json;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private const int HistoryPageSize = 30;
    private long _historyRead;

    // Explicit reads only. The one-second Agent status poll never opens an archive.
    private async Task ReadDeepHistoryAsync(DeepOrganizeScope scope, JsonElement data)
    {
        long page = Number(data, "page"), requestId = Number(data, "requestId");
        if (!scope.Persistent || page < 0 || ReadAccounts() || DeepScope != scope) return;
        var token = _identity.Token;
        long read = ++_historyRead;
        var result = await Task.Run(() =>
        {
            bool available = _deepRegistry.TryReadArchiveIndex(scope, out var history, token);
            int last = Math.Max(0, (history.Count - 1) / HistoryPageSize);
            int current = (int)Math.Min(page, last);
            var rows = history.Reverse().Skip(current * HistoryPageSize).Take(HistoryPageSize).Select(job => new
            {
                job.TaskId, job.Course, phase = job.Phase.ToString(),
                job.Count, journalVersion = job.JournalVersion.ToString(CultureInfo.InvariantCulture),
                date = job.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            }).ToArray();
            return new { available, page = current, last, rows };
        }, token);
        if (CurrentDeep(scope, token) && _deepVisible && read == _historyRead)
            Send("deepHistory", new { identityGeneration = _deepGeneration, requestId, result.available, result.page, result.last, result.rows });
    }

    private Task MoveDeepHistoryAsync(DeepOrganizeScope scope, Guid id, JsonElement data, bool restore)
    {
        if (!scope.Persistent || (!restore && _deepTask != id) ||
            !long.TryParse(TextValue(data, "journalVersion"), NumberStyles.None, CultureInfo.InvariantCulture, out long version) || version < 1)
            return Task.CompletedTask;
        return RunDeepMutationAsync(scope, async token =>
        {
            // Validate the journal version and phase inside the same writer lease as the move.
            bool moved = await CommitDeepAsync(() => restore ? _deepRegistry.TryRestore(scope, id, version)
                : _deepRegistry.TryArchive(scope, id, version), token);
            if (!CurrentDeep(scope, token)) return;
            ++_historyRead;
            if (moved)
            {
                if (restore) _deepTask = id;
                else if (_deepTask == id) _deepTask = default;
            }
            if (!_deepVisible) return;
            DeepNotice(!moved ? "deep.historyFailed" : restore ? "deep.restored" : "deep.archived");
            Send("deepHistoryChanged", new { identityGeneration = _deepGeneration, archived = moved && !restore });
        });
    }
}
