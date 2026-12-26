namespace DawVcs.Application.Common;

/// <summary>
/// Stable presentation-independent stages. Counters apply to one stage, not the whole operation.
/// </summary>
public enum OperationStage
{
    OpeningRepository,
    LoadingMetadata,
    DiscoveringFiles,
    CheckingCache,
    HashingFiles,
    ClassifyingChanges,
    InspectingArtifact,
    Completed,
    DiscoveringDependencies,
    ResolvingDependencies,
    WritingObjects,
    PlanningCheckout,
    CreatingRecoveryCopy,
    StagingFiles,
    PublishingFiles,
    UpdatingReferences,
    UpdatingIndex,
    VerifyingObjects,
    TraversingHistory,
    InspectingArtifacts,
    ProbingEnvironment,
    ConnectingRemote,
    ReadingRemoteReferences,
    TransferringObjects,
    PromotingObjects
}

public enum PublishedChange
{
    StagingIndex,
    LocalBranch,
    Workspace,
    TrackingReferences,
    CloneConfiguration,
    RemoteBranch
}

public enum OperationProgressUnit
{
    Items,
    Bytes
}

/// <summary>
/// An immutable progress observation without paths or localized presentation text.
/// A null total means unknown; zero means a known empty stage. Completion is determined by
/// the operation's task, not by counters or delivery of a queued progress notification.
/// </summary>
public sealed record OperationProgress
{
    public OperationStage Stage { get; }
    public long Completed { get; }
    public long? Total { get; }
    public OperationProgressUnit Unit { get; }

    public long? ObjectsProcessed { get; init; }
    public long? TotalObjects { get; init; }
    public long? BytesProcessed { get; init; }
    public long? TotalBytes { get; init; }
    public PublishedChange? Published { get; init; }

    public OperationProgress(
        OperationStage stage,
        long completed = 0,
        long? total = null,
        OperationProgressUnit unit = OperationProgressUnit.Items)
    {
        if (!Enum.IsDefined(stage)) throw new ArgumentOutOfRangeException(nameof(stage));
        if (!Enum.IsDefined(unit)) throw new ArgumentOutOfRangeException(nameof(unit));
        ArgumentOutOfRangeException.ThrowIfNegative(completed);
        if (total < 0) throw new ArgumentOutOfRangeException(nameof(total));
        if (total.HasValue && completed > total.Value)
        {
            throw new ArgumentOutOfRangeException(nameof(completed), "Completed work cannot exceed the known total.");
        }

        Stage = stage;
        Completed = completed;
        Total = total;
        Unit = unit;
    }
}
