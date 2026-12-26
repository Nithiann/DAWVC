using DawVcs.Adapters.Abstractions;
using DawVcs.Application.Branches;
using DawVcs.Application.Checkouts;
using DawVcs.Application.Commits;
using DawVcs.Application.Dependencies;
using DawVcs.Application.Recovery;
using DawVcs.Application.Remotes;
using DawVcs.Application.Repositories;
using DawVcs.Application.Scanning;
using DawVcs.Application.Staging;
using DawVcs.Domain.Dependencies;
using DawVcs.Domain.Remotes;
using DawVcs.Domain.Repositories;

namespace DawVcs.Cli;

// Only project explicitly selected fields. Never pass an application result to the serializer.
internal sealed partial class JsonResponse
{
    public void Set(InitResult r) => _data = new
    {
        bare = false,
        repositoryId = r.RepositoryId.ToString(),
        r.ProjectName,
        primaryArtifact = r.PrimaryArtifact.Value,
        defaultBranch = r.DefaultBranch.Value,
        r.WasAlreadyInitialized
    };

    public void Set(BareRepositoryResult r) => _data = new
    {
        bare = true,
        repositoryId = r.Configuration.RepositoryId.ToString(),
        r.Configuration.ProjectName,
        primaryArtifact = r.Configuration.PrimaryArtifact.Value,
        defaultBranch = r.Configuration.DefaultBranch.Value
    };

    private static object FileEntry(WorkingTreeItem item) => new
    {
        path = item.Path.Value,
        oldPath = item.OldPath?.Value,
        sizeBytes = item.Size,
        hash = item.Hash?.ToString()
    };

    public void Set(StatusResult r)
    {
        var s = r.Status;
        _data = new
        {
            currentBranch = s.CurrentBranch.Value,
            headCommit = s.HeadCommit?.ToString(),
            s.IsClean,
            staged = s.Staged.Select(FileEntry),
            modified = s.Modified.Select(FileEntry),
            missing = s.Missing.Select(FileEntry),
            renamed = s.Renamed.Select(FileEntry),
            untracked = s.Untracked.Select(FileEntry)
        };
    }

    public void Set(AddResult r) => _data = new { stagedPaths = r.StagedPaths.Select(p => p.Value) };

    public void Set(CommitResult r)
    {
        if (!r.IsComplete) Warn("INCOMPLETE_SNAPSHOT", "The snapshot has incomplete dependencies.");
        _data = new
        {
            created = true,
            commitId = r.CommitId.ToString(),
            snapshotId = r.SnapshotId.ToString(),
            branch = r.Branch.Value,
            r.Message,
            r.Author,
            r.Timestamp,
            r.IsComplete
        };
    }

    public void Set(LogResult r) => _data = new
    {
        entries = r.Entries.Select(e => new
        {
            commitId = e.Id.ToString(),
            snapshotId = e.SnapshotId.ToString(),
            e.Author,
            e.Timestamp,
            e.Message,
            parents = e.Parents.Select(p => p.ToString())
        })
    };

    private static object Branch(BranchInfo b) => new { name = b.Name.Value, commitId = b.CommitId?.ToString(), b.IsCurrent };
    public void Set(IReadOnlyList<BranchInfo> branches) => _data = new { branches = branches.Select(Branch) };
    public void Set(BranchInfo branch) => _data = new { created = Branch(branch) };
    public void Deleted(string name, bool deleted) => _data = new { name, deleted };

    private void RecoveryWarning(string? directory)
    {
        if (directory is not null) Warn("RECOVERY_COPY_CREATED", "A recovery copy was created.");
    }

    public void Set(SwitchResult r)
    {
        RecoveryWarning(r.RecoveryDirectory);
        _data = new
        {
            branch = r.Branch.Value,
            commitId = r.CommitId?.ToString(),
            r.AlreadyOnBranch,
            r.CreatedNewBranch,
            r.RestoredFilesCount,
            recoveryCreated = r.RecoveryDirectory is not null
        };
    }

    public void Set(CheckoutResult r)
    {
        RecoveryWarning(r.RecoveryDirectory);
        _data = new
        {
            commitId = r.CommitId.ToString(),
            snapshotId = r.SnapshotId.ToString(),
            r.RestoredFiles,
            recoveryCreated = r.RecoveryDirectory is not null
        };
    }

    public void Set(MergeResult r) => _data = new
    {
        commitId = r.CommitId.ToString(),
        snapshotId = r.SnapshotId.ToString(),
        branch = r.Branch.Value,
        localParent = r.LocalParent.ToString(),
        incomingParent = r.IncomingParent.ToString(),
        taken = r.Taken == MergeSnapshotChoice.Local ? "local" : "incoming",
        r.RestoredFiles
    };

    public void Set(ScanResult r)
    {
        var d = r.Detection;
        if (d.Status != ProjectDetectionStatus.Valid) Warn("ARTIFACT_WARNING", "Review the artifact detection status.");
        string[] Values(string key) => d.Metadata.TryGetValue(key, out var value)
            ? value.Split(';', StringSplitOptions.RemoveEmptyEntries) : [];
        _data = new
        {
            artifact = r.RelativeArtifactPath.Value,
            r.PrimaryDawName,
            status = d.Status switch
            {
                ProjectDetectionStatus.Valid => "Valid",
                ProjectDetectionStatus.Suspicious => "Suspicious",
                ProjectDetectionStatus.Unsupported => "Unsupported",
                ProjectDetectionStatus.Invalid => "Invalid",
                _ => "Unknown"
            },
            d.Confidence,
            d.DetectedVersion,
            r.RequiresOpaqueFallback,
            durationMs = r.Duration.TotalMilliseconds,
            samples = Values("SamplePaths").Select(s => Path.GetFileName(s.Replace('\\', '/'))),
            plugins = Values("PluginNames"),
            findingCount = d.Findings.Count
        };
    }

    public void Set(BindDependencyResult r)
    {
        if (r.Binding.Status != BindingStatus.Verified) Warn("BINDING_UNVERIFIED", "The binding could not be verified.");
        _data = new
        {
            dependencyId = r.Binding.DependencyId.Value,
            status = r.Binding.Status switch
            {
                BindingStatus.Verified => "Verified",
                BindingStatus.Missing => "Missing",
                BindingStatus.Mismatch => "Mismatch",
                BindingStatus.Unresolved => "Unresolved",
                _ => "Unknown"
            }
        };
    }

    public void Set(IReadOnlyList<WorkspaceRecoveryInfo> items) => _data = new
    {
        pending = items.Select(i => new { i.Id, i.State, i.Files, i.StagedEntries })
    };

    public void Set(WorkspaceRecoveryResult r) => _data = new { r.RolledBack, r.CommittedCleaned };

    private static object Remote(RemoteConfig r) => new
    {
        name = r.Name.Value,
        transport = r.Url.StartsWith("dawvc://", StringComparison.OrdinalIgnoreCase) ? "ssh" : "filesystem"
    };

    public void Set(RemoteListResult r) => _data = new { remotes = r.Remotes.Select(Remote) };
    public void Set(RemoteConfig r) => _data = Remote(r);
    public void Removed(string name, bool removed)
    {
        if (!removed) throw new InvalidOperationException("Remote not found.");
        _data = new { name, removed };
    }

    public void Set(TrackRemoteResult r) => _data = new
    {
        r.RemoteName,
        localBranch = r.LocalBranch.Value,
        remoteBranch = r.RemoteBranch.Value
    };

    private static object? Summary(DoctorReportSummary? s) => s is null ? null : new
    {
        s.ReproducibilityScore,
        s.RequiredPluginsCount,
        s.InstalledPluginsCount,
        s.MissingPluginsCount,
        s.ResolvedAssetsCount,
        s.MissingAssetsCount
    };

    public void Set(CloneResult r) => _data = new
    {
        r.ProjectName,
        defaultBranch = r.DefaultBranch.Value,
        headCommit = r.HeadCommit?.ToString(),
        r.ObjectsFetched,
        r.BytesFetched,
        r.MaterializedFiles,
        doctorSummary = Summary(r.DoctorSummary)
    };

    public void Set(FetchResult r)
    {
        if (r.IsDryRun) Warn("ESTIMATE", "Transfer counts are estimates.");
        _data = new
        {
            r.RemoteName,
            r.IsDryRun,
            r.ObjectsFetched,
            r.BytesFetched,
            updatedRefs = r.UpdatedRefs.Select(item => new
            {
                branch = item.Branch.Value,
                oldCommit = item.OldCommit?.ToString(),
                newCommit = item.NewCommit.ToString()
            })
        };
    }

    public void Set(PullResult r)
    {
        RecoveryWarning(r.RecoveryDirectory);
        if (r.IsDryRun) Warn("ESTIMATE", "Transfer counts are estimates.");
        _data = new
        {
            r.RemoteName,
            r.IsDryRun,
            branch = r.Branch.Value,
            state = r.State switch
            {
                SyncAncestryState.FastForward => "FastForward",
                SyncAncestryState.UpToDate => "UpToDate",
                SyncAncestryState.LocalAhead => "LocalAhead",
                SyncAncestryState.Diverged => "Diverged",
                _ => "Unknown"
            },
            oldCommit = r.OldCommit?.ToString(),
            newCommit = r.NewCommit?.ToString(),
            r.ObjectsFetched,
            r.BytesFetched,
            r.MaterializedFiles,
            recoveryCreated = r.RecoveryDirectory is not null,
            doctorSummary = Summary(r.DoctorSummary)
        };
    }

    public void Set(PushResult r)
    {
        if (r.IsDryRun) Warn("ESTIMATE", "Transfer counts are estimates.");
        _data = new
        {
            r.RemoteName,
            r.IsDryRun,
            localBranch = r.LocalBranch.Value,
            remoteBranch = r.RemoteBranch.Value,
            oldCommit = r.OldCommit?.ToString(),
            newCommit = r.NewCommit.ToString(),
            r.ObjectsTransferred,
            r.BytesTransferred,
            r.UpToDate
        };
    }
}
