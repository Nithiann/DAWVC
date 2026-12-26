using DawVcs.Application.Adapters;
using DawVcs.Application.Common;
using DawVcs.Application.Dependencies;
using DawVcs.Application.Exceptions;
using DawVcs.Application.Operations;
using DawVcs.Application.Recovery;
using DawVcs.Application.Repositories;
using DawVcs.Application.Scanning;
using DawVcs.Domain.Artifacts;
using DawVcs.Domain.Checkouts;
using DawVcs.Domain.Common;
using DawVcs.Domain.Dependencies;
using DawVcs.Domain.Entities;
using DawVcs.Domain.Hashing;
using DawVcs.Domain.Repositories;

namespace DawVcs.Application.Checkouts;

public sealed record CheckoutRequest(
    string RepositoryDirectory,
    string Reference,
    string? RestoreToDirectory = null,
    bool Force = false)
{
    internal RepositoryOperation? Operation { get; init; }
}

public sealed record FastForwardTarget(
    string RepositoryDirectory,
    BranchName Branch,
    CommitId? OldCommitId,
    CommitId NewCommitId)
{
    internal RepositoryOperation? Operation { get; init; }
    public bool RequireExpectedState { get; init; }
}

public sealed record CheckoutResult(
    CommitId CommitId,
    SnapshotId SnapshotId,
    string TargetDirectory,
    IReadOnlyList<string> RestoredFiles,
    string? RecoveryDirectory = null,
    string? ManagedAssetRoot = null,
    IReadOnlyList<string>? ManualInstructions = null,
    IReadOnlyList<DependencyBinding>? ResolvedBindings = null);

/// <summary>
/// Beheert veilige, getrapte (staged) checkout en herstel van snapshots (FR-CHK-001..015, AC-009..013).
/// Past dirty-workspacebeveiliging toe, maakt een recoverykopie bij --force, en biedt automatische rollback bij publicatiefouten via PublicationJournal.
/// </summary>
public class CheckoutUseCase : IUseCase<CheckoutRequest, CheckoutResult>
{
    private readonly Func<string, IRepositoryContext> _contextFactory;
    private readonly IDawAdapterRegistry? _adapterRegistry;
    private readonly Action<string>? _recoveryCheckpoint;

    internal CheckoutUseCase(Func<string, IRepositoryContext> contextFactory, IDawAdapterRegistry? adapterRegistry, Action<string> checkpoint)
        : this(contextFactory, adapterRegistry) => _recoveryCheckpoint = checkpoint;

    public CheckoutUseCase(Func<string, IRepositoryContext> contextFactory, IDawAdapterRegistry? adapterRegistry = null)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _adapterRegistry = adapterRegistry;
    }

    public virtual Task<CheckoutResult> ExecuteAsync(CheckoutRequest request, CancellationToken cancellationToken = default)
        => ExecuteAsync(request, cancellationToken, null);

    public virtual async Task<CheckoutResult> ExecuteAsync(CheckoutRequest request, CancellationToken cancellationToken, IProgress<OperationProgress>? progress)
    {
        ArgumentNullException.ThrowIfNull(request);
        // External restoration has no source workspace mutation; its independent target remains outside this lock scope.
        using var operation = string.IsNullOrWhiteSpace(request.RestoreToDirectory)
            ? RepositoryOperation.Enter(request.RepositoryDirectory, request.Operation, cancellationToken: cancellationToken) : null;
        var result = await ExecuteCoreAsync(request with { Operation = operation }, cancellationToken, progress).ConfigureAwait(false);
        progress?.Report(new OperationProgress(OperationStage.Completed));
        return result;
    }

    private async Task<CheckoutResult> ExecuteCoreAsync(CheckoutRequest request, CancellationToken cancellationToken, IProgress<OperationProgress>? progress)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RepositoryDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reference);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new OperationProgress(OperationStage.OpeningRepository));
        if (string.IsNullOrWhiteSpace(request.RestoreToDirectory)) WorkspaceRecoveryGuard.ThrowIfPending(request.RepositoryDirectory);
        using var context = _contextFactory(request.RepositoryDirectory);
        var repoRoot = !string.IsNullOrWhiteSpace(context.RootPath)
            ? Path.GetFullPath(context.RootPath)
            : Path.GetFullPath(request.RepositoryDirectory);

        var isExternalRestore = !string.IsNullOrWhiteSpace(request.RestoreToDirectory);

        progress?.Report(new OperationProgress(OperationStage.LoadingMetadata));

        // Guard: in-place checkout of a loose commit hash is disallowed (Option 2 for MVP)
        // to prevent accidentally mutating the active branch pointer.
        if (!isExternalRestore)
        {
            var isBranch = BranchName.TryCreate(request.Reference, out var branchName, out _)
                && context.GetBranchCommit(branchName).HasValue;

            if (!isBranch)
            {
                throw new InvalidOperationException(
                    $"Direct checkout of a commit into the active workspace is disabled to prevent accidental branch modification. Use 'dawvc switch <branch>' to switch branches, or 'dawvc checkout {request.Reference} --restore-to <directory>' to restore a snapshot.");
            }
        }

        // 1. Resolve commit reference (branch, full hash of prefix)
        var commitId = context.ResolveReference(request.Reference)
            ?? throw new InvalidOperationException($"Reference '{request.Reference}' could not be resolved to a commit.");

        // 2. Load commit & snapshot
        var commit = await context.LoadCommitAsync(commitId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Commit '{commitId}' not found in repository.");

        var snapshot = await context.LoadSnapshotAsync(commit.SnapshotId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Snapshot '{commit.SnapshotId}' for commit '{commitId}' not found in repository.");

        var entries = snapshot.Project.Root.GetEntries().ToList();
        var entryPaths = entries.Select(e => e.Path.Value).ToList();

        // 3. Pre-materialization guards: path security (FR-CHK-012)
        PathSecurityGuard.ValidateAll(entryPaths);

        progress?.Report(new OperationProgress(OperationStage.VerifyingObjects));

        // 4. Pre-materialization object store check: alle benodigde blobs moeten intact zijn (FR-CHK-001..003)
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!context.ObjectStore.Exists(entry.Blob.Value))
            {
                throw new CheckoutStagingException($"Required object blob '{entry.Blob.Value}' for artifact '{entry.Path.Value}' is missing from the repository object store.");
            }
        }

        // 5. Bestemming en Dirty Workspace controle (FR-CHK-008, FR-CHK-009, FR-CHK-010, AC-009, AC-010)
        string targetDir;
        string? recoveryDir = null;
        CheckoutPlan plan;

        if (isExternalRestore)
        {
            progress?.Report(new OperationProgress(OperationStage.PlanningCheckout));
            // --restore-to: herstel naar aparte directory; active workspace blijft onaangeraakt (AC-009)
            targetDir = Path.GetFullPath(request.RestoreToDirectory!);
            if (WorkspaceRecoveryGuard.HasPending(repoRoot))
            {
                WorkspaceTransaction.GuardDirectory(targetDir);
                static bool Contains(string parent, string child)
                {
                    var relative = Path.GetRelativePath(parent, child);
                    return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                }
                if (Contains(repoRoot, targetDir) || Contains(targetDir, repoRoot))
                    throw new WorkspaceRecoveryRequiredException("Restore for inspection must use a directory outside the pending workspace and its ancestry.");
            }
            for (var parent = targetDir; parent is not null; parent = Path.GetDirectoryName(parent)) WorkspaceRecoveryGuard.ThrowIfPending(parent);
            Directory.CreateDirectory(targetDir);
            plan = new CheckoutPlan(entries.Select(e => new CheckoutAction(e.Path, CheckoutActionKind.Create, TargetHash: e.Hash)).ToList(), []);
        }
        else
        {
            // In-place checkout naar active workspace
            targetDir = repoRoot;

            ProjectSnapshot? currentSnapshot = null;
            var currentBranch = context.GetCurrentBranch();
            var currentBranchCommitId = context.GetBranchCommit(currentBranch);
            if (currentBranchCommitId.HasValue)
            {
                var currentCommit = await context.LoadCommitAsync(currentBranchCommitId.Value, cancellationToken).ConfigureAwait(false);
                if (currentCommit != null)
                {
                    currentSnapshot = await context.LoadSnapshotAsync(currentCommit.SnapshotId, cancellationToken).ConfigureAwait(false);
                }
            }

            var statusUseCase = new StatusUseCase(_contextFactory);
            var statusResult = await statusUseCase.ExecuteAsync(new StatusRequest(repoRoot) { Operation = request.Operation }, cancellationToken,
                progress is null ? null : new NestedOperationProgress(progress)).ConfigureAwait(false);
            var status = statusResult.Status;

            progress?.Report(new OperationProgress(OperationStage.PlanningCheckout));
            plan = await CheckoutPlanner.PlanAsync(repoRoot, currentSnapshot, snapshot, status, cancellationToken).ConfigureAwait(false);

            if (plan.HasConflicts || status.HasStagedChanges || status.HasWorkingTreeModifications)
            {
                if (!request.Force)
                {
                    // Dirty workspace weigert met exitcode 7 (AC-009)
                    throw new DirtyWorkspaceException(status, plan.Conflicts);
                }

                // --force: Maak eerst een volledige recovery copy van conflicterende en lokale bestanden (FR-CHK-010, AC-010)
                var filesToBackup = status.Staged.Select(s => s.Path.Value)
                    .Concat(status.Modified.Select(m => m.Path.Value))
                    .Concat(status.Untracked.Select(u => u.Path.Value))
                    .Concat(plan.Actions.Where(a => a.Kind is CheckoutActionKind.Replace or CheckoutActionKind.Delete).Select(a => a.Path.Value))
                    .Concat(entryPaths.Where(p => File.Exists(Path.Combine(repoRoot, p))))
                    .Distinct(StringComparer.OrdinalIgnoreCase);

                progress?.Report(new OperationProgress(OperationStage.CreatingRecoveryCopy));
                recoveryDir = await RecoveryCopyService.CreateRecoveryCopyAsync(repoRoot, filesToBackup, cancellationToken).ConfigureAwait(false);
            }
        }

        var stagingActions = plan.Actions.Where(a => a.Kind is CheckoutActionKind.Create or CheckoutActionKind.Replace).ToList();
        var stagedCount = 0;
        progress?.Report(new OperationProgress(OperationStage.StagingFiles, 0, stagingActions.Count));

        // 6. Staged materialization op hetzelfde volume (FR-CHK-004, ADR-IO-001)
        var stagingBaseDir = isExternalRestore ? targetDir : Path.Combine(repoRoot, ".dawvc");
        var stagingDir = Path.Combine(stagingBaseDir, $".staging_checkout_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        var restoredFiles = new List<string>();

        try
        {
            // Materialiseer alleen bestanden die gecreëerd of vervangen moeten worden
            foreach (var action in stagingActions)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var entry = entries.First(e => e.Path == action.Path);
                var stagingFilePath = Path.Combine(stagingDir, entry.Path.Value.Replace('/', Path.DirectorySeparatorChar));
                var stagingFileDir = Path.GetDirectoryName(stagingFilePath);
                if (!string.IsNullOrEmpty(stagingFileDir))
                {
                    Directory.CreateDirectory(stagingFileDir);
                }

                await using (var payloadStream = await context.ObjectStore.OpenPayloadStreamAsync(entry.Blob.Value, cancellationToken).ConfigureAwait(false))
                await using (var fileStream = new FileStream(stagingFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
                {
                    await payloadStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
                    await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                // 7. Post-materialization hashverificatie per entry (FR-CHK-005, IMP-0707)
                var actualHash = await Blake3ContentHasher.HashFileAsync(stagingFilePath, cancellationToken).ConfigureAwait(false);
                if (actualHash != entry.Hash)
                {
                    throw new CheckoutStagingException($"Integrity verification failed for staged artifact '{entry.Path.Value}'. Expected hash {entry.Hash}, but got {actualHash}.");
                }
                stagedCount++;
                progress?.Report(new OperationProgress(OperationStage.StagingFiles, stagedCount, stagingActions.Count));
            }

            progress?.Report(new OperationProgress(OperationStage.PublishingFiles));

            // Save intent/backups before publication; external restore remains a separate non-durable operation.
            var previousBranch = !isExternalRestore ? context.GetCurrentBranch() : (BranchName?)null;
            var previousStagedEntries = !isExternalRestore
                ? await context.StagingIndex.GetStagedEntriesAsync(cancellationToken).ConfigureAwait(false)
                : null;
            await using var durable = isExternalRestore ? null : await WorkspaceTransaction.PrepareAsync(context, stagingDir, plan,
                new BranchName(request.Reference), null, null, null, previousStagedEntries ?? [], _recoveryCheckpoint, cancellationToken).ConfigureAwait(false);
            await using var journal = new PublicationJournal(targetDir, Path.Combine(repoRoot, ".dawvc"), () => _recoveryCheckpoint?.Invoke("file-applied"));
            var metadataStarted = false;
            try
            {
                restoredFiles = (await journal.ApplyAsync(stagingDir, plan, cancellationToken).ConfigureAwait(false)).ToList();
                // 9. Werk HEAD en staging index bij (alleen bij in-place checkout)
                if (!isExternalRestore)
                {
                    metadataStarted = true;
                    var branch = new BranchName(request.Reference);
                    context.SetCurrentBranch(branch);
                    _recoveryCheckpoint?.Invoke("refs-updated");

                    // Reset staging index naar schone HEAD toestand
                    await context.StagingIndex.ClearStagedEntriesAsync(cancellationToken).ConfigureAwait(false);
                }

                _recoveryCheckpoint?.Invoke("index-cleared");
                durable?.Commit();
                await journal.CommitAsync().ConfigureAwait(false);
            }
            catch (Exception originalFailure)
            {
                var rollbackFailures = new List<Exception>();
                if (originalFailure is IncompleteRollbackException) rollbackFailures.Add(originalFailure);
                if (!isExternalRestore && metadataStarted)
                {
                    try
                    {
                        if (previousBranch.HasValue)
                        {
                            context.SetCurrentBranch(previousBranch.Value);
                        }
                    }
                    catch (Exception rollbackFailure)
                    {
                        rollbackFailures.Add(rollbackFailure);
                    }

                    try
                    {
                        if (metadataStarted && previousStagedEntries != null)
                        {
                            await context.StagingIndex.ClearStagedEntriesAsync(CancellationToken.None).ConfigureAwait(false);
                            foreach (var entry in previousStagedEntries)
                            {
                                await context.StagingIndex.StageEntryAsync(entry, CancellationToken.None).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (Exception rollbackFailure)
                    {
                        rollbackFailures.Add(rollbackFailure);
                    }
                }

                try
                {
                    await journal.RollbackAsync().ConfigureAwait(false);
                }
                catch (IncompleteRollbackException rollbackFailure)
                {
                    rollbackFailures.Add(rollbackFailure);
                }
                if (rollbackFailures.Count == 0) durable?.RollbackConfirmed();
                if (rollbackFailures.Count > 0)
                {
                    if (!rollbackFailures.Contains(originalFailure)) rollbackFailures.Insert(0, originalFailure);
                    throw new IncompleteRollbackException(context.RootPath, new AggregateException(rollbackFailures));
                }
                throw;
            }
        }
        finally
        {
            // Ruim staging directory altijd op (bij succes of falen)
            if (Directory.Exists(stagingDir))
            {
                try
                {
                    Directory.Delete(stagingDir, recursive: true);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
        }

        progress?.Report(new OperationProgress(OperationStage.ResolvingDependencies) { Published = PublishedChange.Workspace });

        // 10. Dependency Resolution & Local Bindings (FR-BND-001..009, FR-CHK-014, FR-CHK-015, AC-013)
        var resolvedBindings = new List<DependencyBinding>();
        var manualInstructions = new List<string>();

        var managedAssetRoot = Path.Combine(targetDir, "Samples");
        if (!Directory.Exists(managedAssetRoot))
        {
            managedAssetRoot = Path.Combine(targetDir, "Audio");
            if (!Directory.Exists(managedAssetRoot))
            {
                managedAssetRoot = targetDir;
            }
        }

        var primaryEntry = entries.FirstOrDefault(e => e.Role == ArtifactRole.PrimaryProjectFile)
            ?? entries.FirstOrDefault();

        var primaryAdapter = primaryEntry != null && _adapterRegistry != null
            ? _adapterRegistry.FindAdapterForFile(primaryEntry.Path.Value)
            : null;

        if (snapshot.Dependencies.All.Count > 0)
        {
            foreach (var dep in snapshot.Dependencies.All)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var binding = await DependencyResolverPipeline.ResolveAsync(
                    targetDir,
                    dep,
                    context.LocalBindings,
                    knownHashIndex: null,
                    adapter: primaryAdapter,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                resolvedBindings.Add(binding);

                if (dep is PluginDependency plugin && binding.Status != BindingStatus.Verified)
                {
                    manualInstructions.Add($"Plugin missing: {plugin.Plugin.Product} ({plugin.Plugin.Vendor}) [{plugin.Plugin.Format}]. Please install the plugin binary.");
                }
            }

            // Sla op in lokale binding store (blijft machine-lokaal)
            if (!isExternalRestore)
            {
                await context.LocalBindings.SaveAllAsync(resolvedBindings, cancellationToken).ConfigureAwait(false);
            }
        }

        // DAW configuration guidance via adapter (FR-CHK-015)
        if (primaryAdapter != null)
        {
            foreach (var guidance in primaryAdapter.GetCheckoutGuidance(managedAssetRoot, restoredFiles))
            {
                manualInstructions.Add(guidance);
            }
        }
        else
        {
            manualInstructions.Add($"DAW configuration: Configure '{managedAssetRoot}' in your DAW search paths to ensure all samples load automatically.");
        }

        return new CheckoutResult(
            commit.Id,
            snapshot.Id,
            targetDir,
            restoredFiles,
            recoveryDir,
            managedAssetRoot,
            manualInstructions,
            resolvedBindings);
    }

    /// <summary>
    /// Executes a safe fast-forward update of an active branch to a new commit tip (FR-PUL-001..012, AC-030).
    /// Enforces dirty workspace guard, atomic PublicationJournal staging, and branch pointer progression.
    /// </summary>
    public virtual Task<CheckoutResult> ExecuteFastForwardAsync(
        FastForwardTarget target,
        bool force = false,
        CancellationToken cancellationToken = default)
        => ExecuteFastForwardAsync(target, force, cancellationToken, null);

    public virtual async Task<CheckoutResult> ExecuteFastForwardAsync(
        FastForwardTarget target,
        bool force,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress)
    {
        ArgumentNullException.ThrowIfNull(target);
        using var operation = RepositoryOperation.Enter(target.RepositoryDirectory, target.Operation, cancellationToken: cancellationToken);
        var result = await ExecuteFastForwardCoreAsync(target with { Operation = operation }, force, cancellationToken, progress).ConfigureAwait(false);
        progress?.Report(new OperationProgress(OperationStage.Completed));
        return result;
    }

    private async Task<CheckoutResult> ExecuteFastForwardCoreAsync(
        FastForwardTarget target,
        bool force,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.RepositoryDirectory);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new OperationProgress(OperationStage.OpeningRepository));
        WorkspaceRecoveryGuard.ThrowIfPending(target.RepositoryDirectory);
        using var context = _contextFactory(target.RepositoryDirectory);
        var repoRoot = !string.IsNullOrWhiteSpace(context.RootPath)
            ? context.RootPath
            : Path.GetFullPath(target.RepositoryDirectory);

        progress?.Report(new OperationProgress(OperationStage.LoadingMetadata));

        // 1. Load new commit and snapshot
        var newCommit = await context.LoadCommitAsync(target.NewCommitId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Commit '{target.NewCommitId}' not found in repository.");

        var newSnapshot = await context.LoadSnapshotAsync(newCommit.SnapshotId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Snapshot '{newCommit.SnapshotId}' not found in repository.");

        var entries = newSnapshot.Project.Root.GetEntries().ToList();
        var entryPaths = entries.Select(e => e.Path.Value).ToList();

        // 2. Pre-materialization path security (FR-CHK-012)
        PathSecurityGuard.ValidateAll(entryPaths);

        progress?.Report(new OperationProgress(OperationStage.VerifyingObjects));

        // 3. Pre-materialization blob existence
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!context.ObjectStore.Exists(entry.Blob.Value))
            {
                throw new CheckoutStagingException($"Required object blob '{entry.Blob.Value}' for artifact '{entry.Path.Value}' is missing from the repository object store.");
            }
        }

        // 4. Dirty workspace check and planning (FR-PUL-002, AC-032)
        ProjectSnapshot? oldSnapshot = null;
        if (target.OldCommitId.HasValue)
        {
            var oldCommit = await context.LoadCommitAsync(target.OldCommitId.Value, cancellationToken).ConfigureAwait(false);
            if (oldCommit != null)
            {
                oldSnapshot = await context.LoadSnapshotAsync(oldCommit.SnapshotId, cancellationToken).ConfigureAwait(false);
            }
        }

        var statusUseCase = new StatusUseCase(_contextFactory);
        var statusResult = await statusUseCase.ExecuteAsync(new StatusRequest(repoRoot) { Operation = target.Operation }, cancellationToken,
            progress is null ? null : new NestedOperationProgress(progress)).ConfigureAwait(false);
        var status = statusResult.Status;

        progress?.Report(new OperationProgress(OperationStage.PlanningCheckout));
        var plan = await CheckoutPlanner.PlanAsync(repoRoot, oldSnapshot, newSnapshot, status, cancellationToken).ConfigureAwait(false);

        string? recoveryDir = null;
        if (plan.HasConflicts || status.HasStagedChanges || status.HasWorkingTreeModifications)
        {
            if (!force)
            {
                // Dirty workspace guard blocks fast-forward pull with DirtyWorkspaceException (Exit Code 4)
                throw new DirtyWorkspaceException(status, plan.Conflicts);
            }

            var filesToBackup = status.Staged.Select(s => s.Path.Value)
                .Concat(status.Modified.Select(m => m.Path.Value))
                .Concat(status.Untracked.Select(u => u.Path.Value))
                .Concat(plan.Actions.Where(a => a.Kind is CheckoutActionKind.Replace or CheckoutActionKind.Delete).Select(a => a.Path.Value))
                .Concat(entryPaths.Where(p => File.Exists(Path.Combine(repoRoot, p))))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            progress?.Report(new OperationProgress(OperationStage.CreatingRecoveryCopy));
            recoveryDir = await RecoveryCopyService.CreateRecoveryCopyAsync(repoRoot, filesToBackup, cancellationToken).ConfigureAwait(false);
        }

        var stagingActions = plan.Actions.Where(a => a.Kind is CheckoutActionKind.Create or CheckoutActionKind.Replace).ToList();
        var stagedCount = 0;
        progress?.Report(new OperationProgress(OperationStage.StagingFiles, 0, stagingActions.Count));

        // 5. Staged materialization
        var stagingBaseDir = Path.Combine(repoRoot, ".dawvc");
        var stagingDir = Path.Combine(stagingBaseDir, $".staging_checkout_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        var restoredFiles = new List<string>();

        try
        {
            foreach (var action in stagingActions)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var entry = entries.First(e => e.Path == action.Path);
                var stagingFilePath = Path.Combine(stagingDir, entry.Path.Value.Replace('/', Path.DirectorySeparatorChar));
                var stagingFileDir = Path.GetDirectoryName(stagingFilePath);
                if (!string.IsNullOrEmpty(stagingFileDir))
                {
                    Directory.CreateDirectory(stagingFileDir);
                }

                await using (var payloadStream = await context.ObjectStore.OpenPayloadStreamAsync(entry.Blob.Value, cancellationToken).ConfigureAwait(false))
                await using (var fileStream = new FileStream(stagingFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
                {
                    await payloadStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
                    await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                var actualHash = await Blake3ContentHasher.HashFileAsync(stagingFilePath, cancellationToken).ConfigureAwait(false);
                if (actualHash != entry.Hash)
                {
                    throw new CheckoutStagingException($"Integrity verification failed for staged artifact '{entry.Path.Value}'. Expected hash {entry.Hash}, but got {actualHash}.");
                }
                stagedCount++;
                progress?.Report(new OperationProgress(OperationStage.StagingFiles, stagedCount, stagingActions.Count));
            }

            progress?.Report(new OperationProgress(OperationStage.PublishingFiles));

            cancellationToken.ThrowIfCancellationRequested();
            if (target.RequireExpectedState && (context.GetCurrentBranch() != target.Branch || context.GetBranchCommit(target.Branch) != target.OldCommitId))
                throw new RepositoryStateChangedException("Local branch changed before workspace publication. Retry the operation.");
            if (target.RequireExpectedState)
            {
                WorkspaceMutationGuard.Repository(repoRoot);
                WorkspaceMutationGuard.Reference(repoRoot, target.Branch);
                WorkspaceMutationGuard.Artifacts(repoRoot, entries.Select(e => e.Path.Value));
                if (oldSnapshot is not null)
                    WorkspaceMutationGuard.Artifacts(repoRoot, oldSnapshot.Project.Root.GetEntries().Select(e => e.Path.Value));
            }

            var previousBranchCommit = context.GetBranchCommit(target.Branch);
            var previousStagedEntries = await context.StagingIndex.GetStagedEntriesAsync(cancellationToken).ConfigureAwait(false);
            await using var durable = await WorkspaceTransaction.PrepareAsync(context, stagingDir, plan,
                context.GetCurrentBranch(), target.Branch, previousBranchCommit, target.NewCommitId,
                previousStagedEntries ?? [], _recoveryCheckpoint, cancellationToken).ConfigureAwait(false);
            await using var journal = new PublicationJournal(repoRoot, Path.Combine(repoRoot, ".dawvc"), () => _recoveryCheckpoint?.Invoke("file-applied"));
            var metadataStarted = false;
            try
            {
                restoredFiles = (await journal.ApplyAsync(stagingDir, plan, cancellationToken).ConfigureAwait(false)).ToList();
                // Advance branch tip and reset staging index
                metadataStarted = true;
                await context.UpdateBranchCommitAsync(target.Branch, target.NewCommitId, cancellationToken).ConfigureAwait(false);
                _recoveryCheckpoint?.Invoke("refs-updated");
                await context.StagingIndex.ClearStagedEntriesAsync(cancellationToken).ConfigureAwait(false);

                _recoveryCheckpoint?.Invoke("index-cleared");
                durable?.Commit();
                await journal.CommitAsync().ConfigureAwait(false);
            }
            catch (Exception originalFailure)
            {
                var rollbackFailures = new List<Exception>();
                if (originalFailure is IncompleteRollbackException) rollbackFailures.Add(originalFailure);
                try
                {
                    if (metadataStarted && previousBranchCommit.HasValue)
                    {
                        await context.UpdateBranchCommitAsync(target.Branch, previousBranchCommit.Value, CancellationToken.None).ConfigureAwait(false);
                    }
                    else if (metadataStarted) WorkspaceTransaction.RemoveUnbornReference(repoRoot, target.Branch);
                }
                catch (Exception rollbackFailure)
                {
                    rollbackFailures.Add(rollbackFailure);
                }

                try
                {
                    if (metadataStarted && previousStagedEntries != null)
                    {
                        await context.StagingIndex.ClearStagedEntriesAsync(CancellationToken.None).ConfigureAwait(false);
                        foreach (var entry in previousStagedEntries)
                        {
                            await context.StagingIndex.StageEntryAsync(entry, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception rollbackFailure)
                {
                    rollbackFailures.Add(rollbackFailure);
                }

                try
                {
                    await journal.RollbackAsync().ConfigureAwait(false);
                }
                catch (IncompleteRollbackException rollbackFailure)
                {
                    rollbackFailures.Add(rollbackFailure);
                }
                if (rollbackFailures.Count == 0) durable?.RollbackConfirmed();
                if (rollbackFailures.Count > 0)
                {
                    if (!rollbackFailures.Contains(originalFailure)) rollbackFailures.Insert(0, originalFailure);
                    throw new IncompleteRollbackException(context.RootPath, new AggregateException(rollbackFailures));
                }
                throw;
            }
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
            }
        }

        progress?.Report(new OperationProgress(OperationStage.ResolvingDependencies) { Published = PublishedChange.Workspace });

        // 7. Dependency Resolution & Local Bindings
        var resolvedBindings = new List<DependencyBinding>();
        var manualInstructions = new List<string>();

        var managedAssetRoot = Path.Combine(repoRoot, "Samples");
        if (!Directory.Exists(managedAssetRoot))
        {
            managedAssetRoot = Path.Combine(repoRoot, "Audio");
            if (!Directory.Exists(managedAssetRoot))
            {
                managedAssetRoot = repoRoot;
            }
        }

        var primaryEntry = entries.FirstOrDefault(e => e.Role == ArtifactRole.PrimaryProjectFile)
            ?? entries.FirstOrDefault();

        var primaryAdapter = primaryEntry != null && _adapterRegistry != null
            ? _adapterRegistry.FindAdapterForFile(primaryEntry.Path.Value)
            : null;

        if (newSnapshot.Dependencies.All.Count > 0)
        {
            foreach (var dep in newSnapshot.Dependencies.All)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var binding = await DependencyResolverPipeline.ResolveAsync(
                    repoRoot,
                    dep,
                    context.LocalBindings,
                    knownHashIndex: null,
                    adapter: primaryAdapter,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                resolvedBindings.Add(binding);

                if (dep is PluginDependency plugin && binding.Status != BindingStatus.Verified)
                {
                    manualInstructions.Add($"Plugin missing: {plugin.Plugin.Product} ({plugin.Plugin.Vendor}) [{plugin.Plugin.Format}]. Please install the plugin binary.");
                }
            }

            await context.LocalBindings.SaveAllAsync(resolvedBindings, cancellationToken).ConfigureAwait(false);
        }

        if (primaryAdapter != null)
        {
            foreach (var guidance in primaryAdapter.GetCheckoutGuidance(managedAssetRoot, restoredFiles))
            {
                manualInstructions.Add(guidance);
            }
        }
        else
        {
            manualInstructions.Add($"DAW configuration: Configure '{managedAssetRoot}' in your DAW search paths to ensure all samples load automatically.");
        }

        return new CheckoutResult(
            newCommit.Id,
            newSnapshot.Id,
            repoRoot,
            restoredFiles,
            recoveryDir,
            managedAssetRoot,
            manualInstructions,
            resolvedBindings);
    }
}
