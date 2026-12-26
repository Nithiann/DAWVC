using DawVcs.Application.Common;
using DawVcs.Domain.Common;
using DawVcs.Domain.Repositories;

namespace DawVcs.Application.Commits;

public sealed record LogRequest(
    string RepositoryDirectory,
    int? Limit = null);

public sealed record CommitLogEntry(
    CommitId Id,
    SnapshotId SnapshotId,
    string Author,
    DateTimeOffset Timestamp,
    string Message,
    IReadOnlyList<CommitId> Parents);

public sealed record LogResult(
    IReadOnlyList<CommitLogEntry> Entries);

/// <summary>
/// Traverses commit history from HEAD along the first parent chain.
/// </summary>
public sealed class LogUseCase : IUseCase<LogRequest, LogResult>
{
    private readonly Func<string, IRepositoryContext> _contextFactory;

    public LogUseCase(Func<string, IRepositoryContext> contextFactory)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
    }

    public Task<LogResult> ExecuteAsync(LogRequest request, CancellationToken cancellationToken = default)
        => ExecuteAsync(request, cancellationToken, null);

    public async Task<LogResult> ExecuteAsync(LogRequest request, CancellationToken cancellationToken, IProgress<OperationProgress>? progress)
    {
        ArgumentNullException.ThrowIfNull(request);

        cancellationToken.ThrowIfCancellationRequested();
        using var context = _contextFactory(request.RepositoryDirectory);
        progress?.Report(new OperationProgress(OperationStage.TraversingHistory));
        var currentBranch = context.GetCurrentBranch();
        var headCommitId = context.GetBranchCommit(currentBranch);

        cancellationToken.ThrowIfCancellationRequested();
        if (!headCommitId.HasValue)
        {
            return new LogResult(Array.Empty<CommitLogEntry>());
        }

        var entries = new List<CommitLogEntry>();
        var currentId = headCommitId;

        while (currentId.HasValue && (!request.Limit.HasValue || entries.Count < request.Limit.Value))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var commit = await context.LoadCommitAsync(currentId.Value, cancellationToken).ConfigureAwait(false);
            if (commit is null)
            {
                break;
            }

            entries.Add(new CommitLogEntry(
                commit.Id,
                commit.SnapshotId,
                commit.Author,
                commit.Timestamp,
                commit.Message,
                commit.Parents));

            progress?.Report(new OperationProgress(OperationStage.TraversingHistory, entries.Count));
            currentId = commit.Parents.Count > 0 ? commit.Parents[0] : null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new LogResult(entries);
    }
}
