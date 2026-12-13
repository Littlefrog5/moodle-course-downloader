namespace MoodleCourseDownloader.Core;

public sealed record DeepOrganizePoll(DeepOrganizeJob Job, string? Issue = null);

public static class DeepOrganizeProgress
{
    public static bool IsStale(DeepOrganizeJob job, DateTimeOffset now) => job.Phase == DeepOrganizeTaskPhase.Running &&
        job.LastProgressAt is { } previous && now - previous >= TimeSpan.FromMinutes(5);

    public static DeepOrganizeJob Advance(DeepOrganizeJob job, DeepOrganizeStatus status, DeepOrganizeResult? result, DateTimeOffset now)
    {
        if (!job.WaitsForAgent || job.JournalVersion == long.MaxValue || status.TaskId != job.Manifest.TaskId ||
            status.SchemaVersion != DeepOrganizeProtocol.Version || status.Seq <= job.LastSequence ||
            status.ProcessedCount < job.ProcessedCount || status.ProcessedCount > job.Manifest.Items.Length)
            return job;
        return status.Phase switch
        {
            "running" or "failed" => job with
            {
                JournalVersion = job.JournalVersion + 1, LastSequence = status.Seq, LastProgressAt = now,
                ProcessedCount = status.ProcessedCount, StatusMessage = status.Message,
                Phase = status.Phase == "running" ? DeepOrganizeTaskPhase.Running : DeepOrganizeTaskPhase.Failed
            },
            "submitted" when result is not null && result.Seq == status.Seq && status.ProcessedCount == job.Manifest.Items.Length =>
                AcceptImportedResult(job, result, now),
            _ => job
        };
    }

    public static DeepOrganizeJob AcceptImportedResult(DeepOrganizeJob job, DeepOrganizeResult result, DateTimeOffset now)
    {
        if (!job.WaitsForAgent || job.JournalVersion == long.MaxValue || result.TaskId != job.Manifest.TaskId ||
            result.SchemaVersion != DeepOrganizeProtocol.Version || result.Seq <= job.LastSequence ||
            result.Items.Length != job.Manifest.Items.Length) return job;
        return job with
        {
            JournalVersion = job.JournalVersion + 1, Phase = DeepOrganizeTaskPhase.Review, Result = result,
            LastSequence = result.Seq, LastProgressAt = now, ProcessedCount = job.Manifest.Items.Length, StatusMessage = null
        };
    }

    public static DeepOrganizePoll Poll(DeepOrganizeJob job, string directory, DateTimeOffset now)
    {
        if (!job.WaitsForAgent) return new(job);
        var statusRead = DeepOrganizeExchange.ReadStatus(directory, job.Manifest);
        if (statusRead.State == DeepOrganizeReadState.Missing) return new(job);
        if (statusRead.Value is not { } status) return new(job, ReadIssue(statusRead));
        if (status.Seq <= job.LastSequence) return new(job);
        if (status.ProcessedCount < job.ProcessedCount) return new(job, "deep.protocol.progress");

        DeepOrganizeResult? result = null;
        if (status.Phase == "submitted")
        {
            var read = DeepOrganizeExchange.ReadResult(directory, job.Manifest);
            if (read.Value is not { } complete)
                return new(job, read.State == DeepOrganizeReadState.Missing ? "deep.protocol.pair" : ReadIssue(read));
            if (complete.Seq != status.Seq) return new(job, "deep.protocol.pair");
            result = complete;
        }
        var next = Advance(job, status, result, now);
        if (ReferenceEquals(next, job)) return new(job);
        if (next.Phase == DeepOrganizeTaskPhase.Review) next = DeepOrganizeReading.Audit(next, directory);
        return new(next);
    }

    public static string ReadIssue<T>(DeepOrganizeRead<T> read) where T : class => read.Issue ?? read.State switch
    {
        DeepOrganizeReadState.Busy => "deep.protocol.busy",
        DeepOrganizeReadState.Unsafe => "deep.protocol.unsafe",
        DeepOrganizeReadState.Missing => "deep.protocol.missing",
        _ => "deep.protocol.format"
    };
}
