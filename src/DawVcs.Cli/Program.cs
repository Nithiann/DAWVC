using System.CommandLine;
using System.CommandLine.Builder;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Text.Json;

using DawVcs.Adapters.Abstractions;
using DawVcs.Application.Branches;
using DawVcs.Application.Checkouts;
using DawVcs.Application.Commits;
using DawVcs.Application.Common;
using DawVcs.Application.Dependencies;
using DawVcs.Application.Diagnostics;
using DawVcs.Application.Exceptions;
using DawVcs.Application.Recovery;
using DawVcs.Application.Remotes;
using DawVcs.Application.Repositories;
using DawVcs.Application.Scanning;
using DawVcs.Application.Staging;
using DawVcs.Bootstrap;
using DawVcs.Domain.Remotes;
using DawVcs.Domain.Repositories;
using DawVcs.Domain.Storage;
using DawVcs.Infrastructure.Remotes.Ssh;
using DawVcs.Infrastructure.Repositories;

using Microsoft.Extensions.DependencyInjection;

using Spectre.Console;

namespace DawVcs.Cli;

public static class Program
{
    private static readonly string[] MessageAliases = ["-m", "--message"];
    private static readonly string[] LimitAliases = ["-n", "--limit"];
    private static readonly string[] AllAliases = ["-A", "--all"];
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.InputEncoding = System.Text.Encoding.UTF8;
        }
        catch
        {
            // Ignore if console encoding cannot be changed
        }

        var services = new ServiceCollection();
        services.AddDawVcs();

        using var serviceProvider = services.BuildServiceProvider();

        JsonResponse? response = null;
        var rootCommand = new RootCommand("DAWVC — Version control and dependency management for DAWs");

        // Protocol-only stdout: this command runs transiently under OpenSSH.
        var serveCommand = new Command("serve", "Serve configured repositories over SSH (one session per connection)");
        var serveConfig = new Option<string?>("--config", "Host-owned policy file (default: ~/.config/dawvc/serve.json)");
        serveCommand.AddOption(serveConfig);
        serveCommand.SetHandler(async (InvocationContext invocation) =>
        {
            try
            {
                var policy = ServeConfiguration.Load(invocation.ParseResult.GetValueForOption(serveConfig) ?? ServeConfiguration.DefaultPath);
                invocation.ExitCode = await RemoteProtocolServer.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), policy, invocation.GetCancellationToken());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or DawVcs.Domain.Remotes.RemoteException)
            {
                Console.Error.WriteLine("DAWVC host policy could not be loaded. Check the host configuration and permissions locally.");
                invocation.ExitCode = 8;
            }
        });
        rootCommand.AddCommand(serveCommand);

        // --- dawvc init ---
        var initCommand = new Command("init", "Initialize a working repository or an empty bare host repository");
        var initDirOption = new Option<string?>("--dir", "Target directory to initialize (default: current directory)");
        var initNameOption = new Option<string?>("--name", "Custom project name");
        var initPrimaryOption = new Option<string?>("--primary", "Explicit path to the primary DAW project file");
        initCommand.AddOption(initDirOption);
        initCommand.AddOption(initNameOption);
        initCommand.AddOption(initPrimaryOption);
        var initBareOption = new Option<bool>("--bare", "Create an empty hosting repository with the source identity");
        var initFromOption = new Option<string?>("--from", "Source repository path or dawvc:// URL (required with --bare)");
        initCommand.AddOption(initBareOption);
        initCommand.AddOption(initFromOption);

        initCommand.SetHandler(async (InvocationContext invocation) =>
        {
            try
            {
                var parsed = invocation.ParseResult;
                var dir = parsed.GetValueForOption(initDirOption);
                var name = parsed.GetValueForOption(initNameOption);
                var primary = parsed.GetValueForOption(initPrimaryOption);
                var bare = parsed.GetValueForOption(initBareOption);
                var from = parsed.GetValueForOption(initFromOption);
                var targetDir = string.IsNullOrWhiteSpace(dir) ? Directory.GetCurrentDirectory() : dir;
                if (bare)
                {
                    if (string.IsNullOrWhiteSpace(from) || name is not null || primary is not null)
                        throw new ArgumentException("init --bare requires --from <source>; --name and --primary are inherited and cannot be overridden.");
                    var provisioned = await serviceProvider.GetRequiredService<BareRepositoryUseCase>()
                        .ExecuteAsync(new BareRepositoryRequest(from, targetDir), response?.Token ?? invocation.GetCancellationToken(), response?.Progress);
                    if (response is not null) { response.Set(provisioned); return; }
                    AnsiConsole.MarkupLine($"[green]✓[/] Initialized empty bare repository in [bold]{Markup.Escape(PathRedactor.Redact(provisioned.TargetDirectory))}[/]");
                    AnsiConsole.MarkupLine($"  [dim]Repository ID:[/] {provisioned.Configuration.RepositoryId}");
                    return;
                }
                if (from is not null) throw new ArgumentException("--from requires --bare.");
                var useCase = serviceProvider.GetRequiredService<InitRepositoryUseCase>();
                var result = await useCase.ExecuteAsync(new InitRequest(targetDir, name, primary), response?.Token ?? invocation.GetCancellationToken());
                if (response is not null) { response.Set(result); return; }

                if (result.WasAlreadyInitialized)
                {
                    AnsiConsole.MarkupLine($"[yellow]![/] Existing DAWVC repository reinitialized in [bold]{Markup.Escape(PathRedactor.Redact(targetDir))}[/]");
                }
                else
                {
                    AnsiConsole.MarkupLine($"[green]✓[/] Initialized empty DAWVC repository in [bold]{Markup.Escape(PathRedactor.Redact(targetDir))}[/]");
                }

                AnsiConsole.MarkupLine($"  [dim]Repository ID:[/] {result.RepositoryId}");
                AnsiConsole.MarkupLine($"  [dim]Project Name:[/]  {Markup.Escape(result.ProjectName)}");
                AnsiConsole.MarkupLine($"  [dim]Primary File:[/]  [cyan]{Markup.Escape(result.PrimaryArtifact.Value)}[/]");
                AnsiConsole.MarkupLine($"  [dim]Branch:[/]        [yellow]{result.DefaultBranch.Value}[/]");
            }
            catch (Exception) when (response is not null) { throw; }
            catch (OperationCanceledException) { invocation.ExitCode = 130; WriteError("Initialization cancelled; inspect the destination before retrying."); }
            catch (RemoteException ex) { invocation.ExitCode = 8; WriteError(ex.Message); }
            catch (PathSecurityException ex) { invocation.ExitCode = 3; WriteError(ex.Message); }
            catch (ArgumentException ex) { invocation.ExitCode = 7; WriteError(ex.Message); }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex) { invocation.ExitCode = 1; WriteError(ex.Message); }
        });

        // Explicit whole-snapshot resolution; no semantic FLP merge or implicit Fetch.
        var mergeCommand = new Command("merge", "Resolve diverged history by choosing one complete project snapshot");
        var mergeReference = new Argument<string>("reference", "Fetched tracking ref, local branch or commit ID");
        var mergeTake = new Option<string>("--take", "Required: local or incoming (entire project snapshot)") { IsRequired = true };
        var mergeMessage = new Option<string>(MessageAliases, "Merge commit message") { IsRequired = true };
        var mergeAuthor = new Option<string?>("--author", "Author name/identity");
        var mergeDir = new Option<string?>("--dir", "Working repository directory");
        mergeCommand.AddArgument(mergeReference);
        mergeCommand.AddOption(mergeTake);
        mergeCommand.AddOption(mergeMessage);
        mergeCommand.AddOption(mergeAuthor);
        mergeCommand.AddOption(mergeDir);
        mergeCommand.SetHandler(async (InvocationContext invocation) =>
        {
            try
            {
                var parsed = invocation.ParseResult;
                var take = parsed.GetValueForOption(mergeTake) switch
                {
                    "local" => MergeSnapshotChoice.Local,
                    "incoming" => MergeSnapshotChoice.Incoming,
                    _ => throw new ArgumentException("--take must be local or incoming; it selects the complete project snapshot.")
                };
                var result = await serviceProvider.GetRequiredService<MergeUseCase>().ExecuteAsync(new MergeRequest(
                    ResolveRepoDirectory(parsed.GetValueForOption(mergeDir)), parsed.GetValueForArgument(mergeReference),
                    take, parsed.GetValueForOption(mergeMessage)!, parsed.GetValueForOption(mergeAuthor)), response?.Token ?? invocation.GetCancellationToken(), response?.Progress);
                if (response is not null) { response.Set(result); return; }
                AnsiConsole.MarkupLine($"[green]✓[/] Created merge [bold]{result.CommitId.ToString()[..8]}[/] using the {take.ToString().ToLowerInvariant()} snapshot; both parent histories are preserved.");
            }
            catch (Exception) when (response is not null) { throw; }
            catch (DirtyWorkspaceException ex) { invocation.ExitCode = 4; WriteError(ex.Message); }
            catch (RepositoryStateChangedException ex) { invocation.ExitCode = 7; WriteError(ex.Message); }
            catch (ArgumentException ex) { invocation.ExitCode = 7; WriteError(ex.Message); }
            catch (InvalidEnvelopeException ex) { invocation.ExitCode = 3; WriteError(ex.Message); }
            catch (PathSecurityException ex) { invocation.ExitCode = 3; WriteError(ex.Message); }
            catch (CheckoutStagingException ex) { invocation.ExitCode = 3; WriteError(ex.Message); }
            catch (FileNotFoundException ex) { invocation.ExitCode = 3; WriteError(ex.Message); }
            catch (OperationCanceledException) { invocation.ExitCode = 130; WriteError("Merge cancelled. Inspect the current branch before retrying; a completed publication is not undone."); }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex) { invocation.ExitCode = 1; WriteError(ex.Message); }
        });

        var recoverCommand = new Command("recover", "Inspect or roll back interrupted workspace publication");
        var recoverDir = new Option<string?>("--dir", "Working repository directory");
        var recoverRollback = new Option<bool>("--rollback", "Explicitly restore the previous workspace/ref/staging state; committed transactions are verified and cleaned");
        recoverCommand.AddOption(recoverDir);
        recoverCommand.AddOption(recoverRollback);
        recoverCommand.SetHandler(async (InvocationContext invocation) =>
        {
            try
            {
                var root = ResolveRepoDirectory(invocation.ParseResult.GetValueForOption(recoverDir));
                if (invocation.ParseResult.GetValueForOption(recoverRollback))
                {
                    var result = await serviceProvider.GetRequiredService<WorkspaceRecoveryUseCase>().RollbackAsync(root, response?.Token ?? invocation.GetCancellationToken(), response?.Progress);
                    if (response is not null) { response.Set(result); return; }
                    AnsiConsole.MarkupLine($"[green]✓[/] Recovery finished: {result.RolledBack} rolled back, {result.CommittedCleaned} committed transaction(s) cleaned.");
                }
                else
                {
                    var pending = await WorkspaceRecoveryUseCase.InspectAsync(root, response?.Token ?? invocation.GetCancellationToken());
                    if (response is not null) { response.Set(pending); return; }
                    foreach (var item in pending) AnsiConsole.MarkupLine($"[yellow]{item.Id}[/] {item.State}: {item.Files} file(s), {item.StagedEntries} saved staged entry/entries.");
                    if (pending.Count == 0) AnsiConsole.MarkupLine("No pending workspace transactions.");
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { invocation.ExitCode = 11; WriteError(ex.Message); }
            catch (WorkspaceRecoveryRequiredException ex) { invocation.ExitCode = 10; WriteError(ex.Message); }
            catch (OperationCanceledException) { invocation.ExitCode = 130; WriteError("Recovery cancelled; retain the transaction and retry after inspecting state."); }
            catch (Exception ex) { invocation.ExitCode = 10; WriteError(ex.Message); }
        });

        // --- dawvc commit ---
        var commitCommand = new Command("commit", "Record changes to the repository");
        var commitMessageOption = new Option<string>(MessageAliases, "Commit message describing the changes") { IsRequired = true };
        var commitAuthorOption = new Option<string?>("--author", "Author name/identity");
        var commitDirOption = new Option<string?>("--dir", "Repository directory");
        var commitAllowIncompleteOption = new Option<bool>("--allow-incomplete", "Allow commit even if required bundle dependencies are missing (marks snapshot incomplete)");
        var commitConsolidateOption = new Option<bool>("--consolidate", "Copy bundled external audio samples to the local project './Samples/' directory");
        commitCommand.AddOption(commitMessageOption);
        commitCommand.AddOption(commitAuthorOption);
        commitCommand.AddOption(commitDirOption);
        commitCommand.AddOption(commitAllowIncompleteOption);
        commitCommand.AddOption(commitConsolidateOption);

        commitCommand.SetHandler(async (message, author, dir, allowIncomplete, consolidate) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<CommitUseCase>();
                var result = await useCase.ExecuteAsync(new CommitRequest(repoDir, message, author, allowIncomplete, consolidate), response?.Token ?? default, response?.Progress);
                if (response is not null) { response.Set(result); return; }

                AnsiConsole.MarkupLine($"[green]✓[/] ([yellow]{result.Branch.Value}[/] [bold]{result.CommitId.ToString()[..8]}[/]) {Markup.Escape(result.Message)}");
                AnsiConsole.MarkupLine($"  [dim]Author:[/]   {Markup.Escape(result.Author)}");
                AnsiConsole.MarkupLine($"  [dim]Snapshot:[/] {result.SnapshotId.ToString()[..8]}");
                if (!result.IsComplete)
                {
                    AnsiConsole.MarkupLine($"  [yellow]![/] [bold yellow]Incomplete snapshot:[/] {Markup.Escape(result.IncompleteReason ?? "Ontbrekende afhankelijkheden")}");
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (IncompleteDependencyException ex)
            {
                WriteError($"Incomplete dependency (Exit Code 5): {ex.Message}", 5);
                AnsiConsole.MarkupLine("[yellow]Remediation:[/] Add the missing files to the project directory or use [bold]dawvc commit -m \"...\" --allow-incomplete[/]");
            }
            catch (NothingToCommitException ex)
            {
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(PathRedactor.Redact(ex.Message))}[/]");
                Environment.ExitCode = 0;
            }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, commitMessageOption, commitAuthorOption, commitDirOption, commitAllowIncompleteOption, commitConsolidateOption);

        // --- dawvc log ---
        var logCommand = new Command("log", "Show commit history");
        var logLimitOption = new Option<int?>(LimitAliases, "Number of commits to show");
        var logDirOption = new Option<string?>("--dir", "Repository directory");
        logCommand.AddOption(logLimitOption);
        logCommand.AddOption(logDirOption);

        logCommand.SetHandler(async (limit, dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<LogUseCase>();
                var result = await useCase.ExecuteAsync(new LogRequest(repoDir, limit), response?.Token ?? default, response?.Progress);
                if (response is not null) { response.Set(result); return; }

                if (result.Entries.Count == 0)
                {
                    AnsiConsole.MarkupLine("[dim]No commits found on current branch.[/]");
                    return;
                }

                foreach (var entry in result.Entries)
                {
                    AnsiConsole.MarkupLine($"[yellow]commit {entry.Id}[/]");
                    AnsiConsole.MarkupLine($"Author:    {Markup.Escape(entry.Author)}");
                    AnsiConsole.MarkupLine($"Date:      {entry.Timestamp:yyyy-MM-dd HH:mm:ss zzz}");
                    AnsiConsole.MarkupLine($"Snapshot:  [dim]{entry.SnapshotId}[/]");
                    if (entry.Parents.Count > 1)
                        AnsiConsole.MarkupLine($"Parents:   [dim]{string.Join(" ", entry.Parents)}[/]");
                    AnsiConsole.WriteLine();
                    AnsiConsole.WriteLine($"    {entry.Message}");
                    AnsiConsole.WriteLine();
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, logLimitOption, logDirOption);

        // --- dawvc checkout ---
        var checkoutCommand = new Command("checkout", "Restore a commit or branch in the workspace or another directory");
        var checkoutRefArg = new Argument<string>("reference", "Commit hash or branch name to checkout");
        var checkoutRestoreToOption = new Option<string?>("--restore-to", "Target directory to restore project artifacts into without touching active workspace");
        var checkoutForceOption = new Option<bool>("--force", "Force checkout on a dirty workspace after creating a full recovery copy");
        var checkoutDirOption = new Option<string?>("--dir", "Repository directory");
        checkoutCommand.AddArgument(checkoutRefArg);
        checkoutCommand.AddOption(checkoutRestoreToOption);
        checkoutCommand.AddOption(checkoutForceOption);
        checkoutCommand.AddOption(checkoutDirOption);

        checkoutCommand.SetHandler(async (reference, restoreTo, force, dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<CheckoutUseCase>();
                var result = await useCase.ExecuteAsync(new CheckoutRequest(repoDir, reference, restoreTo, force), response?.Token ?? default, response?.Progress);
                if (response is not null) { response.Set(result); return; }

                if (!string.IsNullOrEmpty(result.RecoveryDirectory))
                {
                    AnsiConsole.MarkupLine($"[yellow]⚠ Recovery copy created:[/] [dim]{Markup.Escape(PathRedactor.Redact(result.RecoveryDirectory))}[/]");
                }

                AnsiConsole.MarkupLine($"[green]✓[/] Successfully checked out snapshot [dim]{result.SnapshotId.ToString()[..8]}[/] to [cyan]{Markup.Escape(PathRedactor.Redact(result.TargetDirectory))}[/]");

                var sampleFiles = result.RestoredFiles.Where(f => f.StartsWith("Samples/", StringComparison.OrdinalIgnoreCase) || f.StartsWith("Samples\\", StringComparison.OrdinalIgnoreCase)).ToList();
                var otherFiles = result.RestoredFiles.Except(sampleFiles).ToList();

                foreach (var file in otherFiles)
                {
                    AnsiConsole.MarkupLine($"  [green]+[/] {Markup.Escape(file)}");
                }

                if (sampleFiles.Count > 0)
                {
                    if (sampleFiles.Count <= 5)
                    {
                        foreach (var sample in sampleFiles)
                        {
                            AnsiConsole.MarkupLine($"  [green]+[/] {Markup.Escape(sample)}");
                        }
                    }
                    else
                    {
                        AnsiConsole.MarkupLine($"  [green]+[/] {sampleFiles.Count} bundled audio sample(s) materialized in [cyan]'./Samples/'[/]");
                    }
                }

                if (result.ManualInstructions is not null && result.ManualInstructions.Count > 0)
                {
                    AnsiConsole.MarkupLine("\n[bold yellow]Instructions & Next Steps:[/]");
                    foreach (var instruction in result.ManualInstructions)
                    {
                        AnsiConsole.MarkupLine($"  [dim]•[/] {Markup.Escape(instruction)}");
                    }
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (DirtyWorkspaceException ex)
            {
                WriteError(ex.Message, 7);
            }
            catch (IncompleteDependencyException ex)
            {
                WriteError(ex.Message, 5);
            }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, checkoutRefArg, checkoutRestoreToOption, checkoutForceOption, checkoutDirOption);

        // --- dawvc bind ---
        var bindCommand = new Command("bind", "Bind a dependency to a local file or directory");
        var bindDepIdArg = new Argument<string>("dependency-id", "The ID of the dependency to bind");
        var bindPathArg = new Argument<string>("path", "The local filesystem path to bind to");
        var bindDirOption = new Option<string?>("--dir", "Repository directory");
        bindCommand.AddArgument(bindDepIdArg);
        bindCommand.AddArgument(bindPathArg);
        bindCommand.AddOption(bindDirOption);

        bindCommand.SetHandler(async (depId, path, dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<BindDependencyUseCase>();
                var result = await useCase.ExecuteAsync(new BindDependencyRequest(repoDir, depId, path), response?.Token ?? default);
                if (response is not null) { response.Set(result); return; }
                var b = result.Binding;
                var redactedLocator = PathRedactor.Redact(b.Locator);

                switch (b.Status)
                {
                    case Domain.Dependencies.BindingStatus.Verified:
                        AnsiConsole.MarkupLine($"[green]✓[/] Bound [cyan]{Markup.Escape(b.DependencyId.Value)}[/] to [cyan]{Markup.Escape(redactedLocator)}[/] ([green]Verified[/])");
                        break;
                    case Domain.Dependencies.BindingStatus.Mismatch:
                        AnsiConsole.MarkupLine($"[yellow]⚠[/] Bound [cyan]{Markup.Escape(b.DependencyId.Value)}[/] to [cyan]{Markup.Escape(redactedLocator)}[/] ([red]Mismatch[/] - content hash differs!)");
                        break;
                    case Domain.Dependencies.BindingStatus.Missing:
                        AnsiConsole.MarkupLine($"[red]✗[/] Bound [cyan]{Markup.Escape(b.DependencyId.Value)}[/] to [cyan]{Markup.Escape(redactedLocator)}[/] ([red]Missing[/] - file not found!)");
                        break;
                    default:
                        AnsiConsole.MarkupLine($"[dim]?[/] Bound [cyan]{Markup.Escape(b.DependencyId.Value)}[/] to [cyan]{Markup.Escape(redactedLocator)}[/] ([yellow]{b.Status}[/])");
                        break;
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, bindDepIdArg, bindPathArg, bindDirOption);

        // --- dawvc status ---
        var statusCommand = new Command("status", "Show the working tree status");
        var statusDirOption = new Option<string?>("--dir", "Repository directory");
        statusCommand.AddOption(statusDirOption);

        statusCommand.SetHandler(async (dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<StatusUseCase>();
                var result = await useCase.ExecuteAsync(new StatusRequest(repoDir), response?.Token ?? default, response?.Progress);
                if (response is not null) { response.Set(result); return; }
                var s = result.Status;

                AnsiConsole.MarkupLine($"On branch [yellow]{s.CurrentBranch.Value}[/]");
                if (!s.HeadCommit.HasValue)
                {
                    AnsiConsole.MarkupLine("\nNo commits yet\n");
                }

                if (s.HasStagedChanges)
                {
                    AnsiConsole.MarkupLine("\nChanges to be committed:");
                    AnsiConsole.MarkupLine("  [dim](use \"dawvc commit\" to record changes)[/]\n");
                    foreach (var item in s.Staged)
                    {
                        AnsiConsole.MarkupLine($"\t[green]staged:[/]   {Markup.Escape(item.Path.Value)}");
                    }
                }

                if (s.HasWorkingTreeModifications)
                {
                    AnsiConsole.MarkupLine("\nChanges not staged for commit:");
                    AnsiConsole.MarkupLine("  [dim](use \"dawvc add <file>...\" to update what will be committed)[/]\n");
                    foreach (var item in s.Modified)
                    {
                        AnsiConsole.MarkupLine($"\t[red]modified:[/] {Markup.Escape(item.Path.Value)}");
                    }
                    foreach (var item in s.Missing)
                    {
                        AnsiConsole.MarkupLine($"\t[red]deleted:[/]  {Markup.Escape(item.Path.Value)}");
                    }
                }

                if (s.Renamed.Count > 0)
                {
                    AnsiConsole.MarkupLine("\nRenamed files:");
                    foreach (var item in s.Renamed)
                    {
                        AnsiConsole.MarkupLine($"\t[cyan]renamed:[/]  {Markup.Escape(item.OldPath?.Value ?? string.Empty)} -> {Markup.Escape(item.Path.Value)}");
                    }
                }

                if (s.HasUntrackedAssets)
                {
                    AnsiConsole.MarkupLine("\nUntracked files:");
                    AnsiConsole.MarkupLine("  [dim](use \"dawvc add <file>...\" to include in what will be committed)[/]\n");
                    foreach (var item in s.Untracked)
                    {
                        AnsiConsole.MarkupLine($"\t[yellow]{Markup.Escape(item.Path.Value)}[/]");
                    }
                }

                if (s.IsClean)
                {
                    AnsiConsole.MarkupLine("nothing to commit, working tree clean");
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, statusDirOption);

        // --- dawvc add ---
        var addCommand = new Command("add", "Add file contents to the staging area");
        var addPathsArg = new Argument<string[]>("paths", "Files to stage") { Arity = ArgumentArity.ZeroOrMore };
        var addAllOption = new Option<bool>(AllAliases, "Add all untracked and modified files to staging");
        var addDirOption = new Option<string?>("--dir", "Repository directory");
        addCommand.AddArgument(addPathsArg);
        addCommand.AddOption(addAllOption);
        addCommand.AddOption(addDirOption);

        addCommand.SetHandler(async (paths, all, dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<AddUseCase>();
                var result = await useCase.ExecuteAsync(new AddRequest(repoDir, paths, all), response?.Token ?? default, response?.Progress);
                if (response is not null) { response.Set(result); return; }

                AnsiConsole.MarkupLine($"[green]✓[/] Staged [bold]{result.StagedPaths.Count}[/] file(s)");
                foreach (var path in result.StagedPaths)
                {
                    AnsiConsole.MarkupLine($"  [green]+[/] {Markup.Escape(path.Value)}");
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, addPathsArg, addAllOption, addDirOption);

        // --- dawvc scan ---
        var scanCommand = new Command("scan", "Inspect and validate project files and detect DAW dependencies");
        var scanDirOption = new Option<string?>("--dir", "Working directory to scan (default: current directory)");
        var scanFileOption = new Option<string?>("--file", "Explicit path to the project file to scan");
        var scanTimeoutOption = new Option<int?>("--timeout", "Maximum scan timeout in seconds (default: 5)");
        scanCommand.AddOption(scanDirOption);
        scanCommand.AddOption(scanFileOption);
        scanCommand.AddOption(scanTimeoutOption);

        scanCommand.SetHandler(async (dir, file, timeoutSec) =>
        {
            try
            {
                var targetDir = string.IsNullOrWhiteSpace(dir) ? Directory.GetCurrentDirectory() : Path.GetFullPath(dir);
                var useCase = serviceProvider.GetRequiredService<ScanUseCase>();
                var timeout = timeoutSec.HasValue ? TimeSpan.FromSeconds(timeoutSec.Value) : ScanUseCase.DefaultTimeout;

                var result = await useCase.ExecuteAsync(new ScanRequest(targetDir, file, timeout), response?.Token ?? default, response?.Progress);
                if (response is not null) { response.Set(result); return; }
                var detection = result.Detection;

                string statusColor = detection.Status switch
                {
                    ProjectDetectionStatus.Valid => "green",
                    ProjectDetectionStatus.Suspicious => "yellow",
                    ProjectDetectionStatus.Unsupported => "darkorange",
                    ProjectDetectionStatus.Invalid => "red",
                    _ => "grey"
                };

                AnsiConsole.WriteLine();
                var rule = new Rule($"[bold]Project Scan — {Markup.Escape(result.PrimaryDawName ?? "Unknown DAW")}[/]");
                rule.LeftJustified();
                AnsiConsole.Write(rule);

                var table = new Table().Border(TableBorder.Rounded);
                table.AddColumn("Property");
                table.AddColumn("Value");

                table.AddRow("Artifact", Markup.Escape(result.RelativeArtifactPath.Value));
                table.AddRow("Status", $"[{statusColor}]{detection.Status}[/]");
                table.AddRow("Confidence", $"{Math.Round(detection.Confidence * 100, 1)}%");
                if (!string.IsNullOrEmpty(detection.DetectedVersion))
                {
                    table.AddRow("Version", Markup.Escape(detection.DetectedVersion));
                }
                if (detection.Metadata.TryGetValue("ReleaseName", out var release))
                {
                    table.AddRow("Release", Markup.Escape(release));
                }
                if (detection.Metadata.TryGetValue("ProjectTitle", out var title))
                {
                    table.AddRow("Title", Markup.Escape(title));
                }
                if (detection.Metadata.TryGetValue("ChannelCount", out var channels))
                {
                    table.AddRow("Channels", Markup.Escape(channels));
                }
                if (detection.Metadata.TryGetValue("Ppq", out var ppq))
                {
                    table.AddRow("PPQ", Markup.Escape(ppq));
                }
                if (detection.Metadata.TryGetValue("TempoBpm", out var tempo))
                {
                    table.AddRow("Tempo", $"{Markup.Escape(tempo)} BPM");
                }
                table.AddRow("Duration", $"{result.Duration.TotalMilliseconds:F1} ms");

                AnsiConsole.Write(table);

                if (detection.Metadata.TryGetValue("SamplePaths", out var samplePaths) && !string.IsNullOrWhiteSpace(samplePaths))
                {
                    var samples = samplePaths.Split(';', StringSplitOptions.RemoveEmptyEntries);
                    var tree = new Tree($"[bold]Referenced Samples ({samples.Length})[/]");
                    foreach (var s in samples)
                    {
                        tree.AddNode(Markup.Escape(PathRedactor.Redact(s)));
                    }
                    AnsiConsole.Write(tree);
                }

                if (detection.Metadata.TryGetValue("PluginNames", out var pluginNames) && !string.IsNullOrWhiteSpace(pluginNames))
                {
                    var plugins = pluginNames.Split(';', StringSplitOptions.RemoveEmptyEntries);
                    var tree = new Tree($"[bold]Referenced Plugins ({plugins.Length})[/]");
                    foreach (var p in plugins)
                    {
                        tree.AddNode(Markup.Escape(p));
                    }
                    AnsiConsole.Write(tree);
                }

                if (detection.Findings.Count > 0)
                {
                    AnsiConsole.MarkupLine("\n[bold]Findings:[/]");
                    foreach (var finding in detection.Findings)
                    {
                        AnsiConsole.MarkupLine($"  • {Markup.Escape(PathRedactor.Redact(finding))}");
                    }
                }

                if (result.RequiresOpaqueFallback)
                {
                    AnsiConsole.MarkupLine("\n[yellow]Note: This project will be safely tracked as an opaque artifact without blocking commits (FR-FLP-008).[/]");
                }
                AnsiConsole.WriteLine();
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, scanDirOption, scanFileOption, scanTimeoutOption);

        // --- dawvc branch ---
        var branchCommand = new Command("branch", "List, create, or delete branches");
        var branchNameArg = new Argument<string?>("name", "Branch name to create") { Arity = ArgumentArity.ZeroOrOne };
        var branchStartArg = new Argument<string?>("start-point", "Starting commit or reference") { Arity = ArgumentArity.ZeroOrOne };
        var branchDeleteOption = new Option<string?>(["-d", "--delete"], "Delete a branch");
        var branchForceDeleteOption = new Option<string?>(["-D", "--force-delete"], "Force delete a branch");
        var branchDirOption = new Option<string?>("--dir", "Repository directory");

        branchCommand.AddArgument(branchNameArg);
        branchCommand.AddArgument(branchStartArg);
        branchCommand.AddOption(branchDeleteOption);
        branchCommand.AddOption(branchForceDeleteOption);
        branchCommand.AddOption(branchDirOption);

        branchCommand.SetHandler(async (name, startPoint, deleteName, forceDeleteName, dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<BranchUseCase>();

                var branchToDelete = forceDeleteName ?? deleteName;
                if (!string.IsNullOrWhiteSpace(branchToDelete))
                {
                    var deleted = await useCase.DeleteAsync(new BranchDeleteRequest(repoDir, branchToDelete, forceDeleteName != null), response?.Token ?? default);
                    if (response is not null) { response.Deleted(branchToDelete, deleted); return; }
                    AnsiConsole.MarkupLine($"[green]✓[/] Deleted branch [yellow]{Markup.Escape(branchToDelete)}[/]");
                    return;
                }

                if (!string.IsNullOrWhiteSpace(name))
                {
                    var created = await useCase.CreateAsync(new BranchCreateRequest(repoDir, name, startPoint), response?.Token ?? default);
                    if (response is not null) { response.Set(created); return; }
                    AnsiConsole.MarkupLine($"[green]✓[/] Created branch [yellow]{Markup.Escape(created.Name.Value)}[/] at [bold]{(created.CommitId?.ToString()[..8] ?? "HEAD")}[/]");
                    return;
                }

                // List branches
                var branches = await useCase.ListAsync(repoDir, response?.Token ?? default);
                if (response is not null) { response.Set(branches); return; }
                foreach (var b in branches)
                {
                    var commitShort = b.CommitId.HasValue ? b.CommitId.Value.ToString()[..8] : "(no commits)";
                    if (b.IsCurrent)
                    {
                        AnsiConsole.MarkupLine($"* [bold green]{Markup.Escape(b.Name.Value)}[/] [dim]{commitShort}[/]");
                    }
                    else
                    {
                        AnsiConsole.MarkupLine($"  {Markup.Escape(b.Name.Value)} [dim]{commitShort}[/]");
                    }
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, branchNameArg, branchStartArg, branchDeleteOption, branchForceDeleteOption, branchDirOption);

        // --- dawvc switch ---
        var switchCommand = new Command("switch", "Switch branches or restore working tree files");
        var switchBranchArg = new Argument<string>("branch", "Branch name to switch to");
        var switchCreateOption = new Option<bool>(["-c", "-b", "--create"], "Create and switch to a new branch");
        var switchStartPointOption = new Option<string?>("--start-point", "Starting commit when creating a new branch");
        var switchForceOption = new Option<bool>(["-f", "--force"], "Proceed and create a recovery copy if workspace is dirty");
        var switchDirOption = new Option<string?>("--dir", "Repository directory");

        switchCommand.AddArgument(switchBranchArg);
        switchCommand.AddOption(switchCreateOption);
        switchCommand.AddOption(switchStartPointOption);
        switchCommand.AddOption(switchForceOption);
        switchCommand.AddOption(switchDirOption);

        switchCommand.SetHandler(async (branch, create, startPoint, force, dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<SwitchUseCase>();
                var result = await useCase.ExecuteAsync(new SwitchRequest(repoDir, branch, create, startPoint, force), response?.Token ?? default, response?.Progress);
                if (response is not null) { response.Set(result); return; }

                if (result.AlreadyOnBranch)
                {
                    AnsiConsole.MarkupLine($"Already on '[yellow]{Markup.Escape(result.Branch.Value)}[/]'");
                    return;
                }

                if (result.CreatedNewBranch)
                {
                    AnsiConsole.MarkupLine($"[green]✓[/] Switched to a new branch '[yellow]{Markup.Escape(result.Branch.Value)}[/]'");
                }
                else
                {
                    AnsiConsole.MarkupLine($"[green]✓[/] Switched to branch '[yellow]{Markup.Escape(result.Branch.Value)}[/]'");
                }

                if (!string.IsNullOrEmpty(result.RecoveryDirectory))
                {
                    AnsiConsole.MarkupLine($"  [yellow]⚠ Recovery copy created:[/] [dim]{Markup.Escape(PathRedactor.Redact(result.RecoveryDirectory))}[/]");
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (DirtyWorkspaceException ex)
            {
                WriteError($"Dirty workspace (Exit Code 7): {ex.Message}", 7);
                AnsiConsole.MarkupLine("[yellow]Remediation:[/] Commit or stage your changes, or use [bold]dawvc switch --force <branch>[/] to create a recovery copy.");
            }
            catch (CheckoutStagingException ex)
            {
                WriteError($"Staging conflict (Exit Code 7): {ex.Message}", 7);
                AnsiConsole.MarkupLine("[yellow]Remediation:[/] Commit or stage your changes, or use [bold]dawvc switch --force <branch>[/] to create a recovery copy.");
            }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, switchBranchArg, switchCreateOption, switchStartPointOption, switchForceOption, switchDirOption);

        // --- dawvc doctor ---
        var doctorCommand = new Command("doctor", "Evaluate repository health, dependency reproducibility, and DAW environment");
        var doctorJsonOption = new Option<bool>("--json", "Output diagnostics report as JSON");
        var doctorDirOption = new Option<string?>("--dir", "Repository directory");

        doctorCommand.AddOption(doctorJsonOption);
        doctorCommand.AddOption(doctorDirOption);

        doctorCommand.SetHandler(async (json, dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<DoctorUseCase>();
                var report = await useCase.ExecuteAsync(new DoctorRequest(repoDir), response?.Token ?? default, response?.Progress);

                if (json)
                {
                    var jsonStr = JsonSerializer.Serialize(report, JsonOptions);
                    Console.WriteLine(jsonStr);
                }
                else
                {
                    AnsiConsole.MarkupLine("\n[bold]DAWVC Doctor Diagnostic Report[/]\n");

                    // 1. Artifacts
                    AnsiConsole.MarkupLine("[bold underline]1. Artifact Integrity[/]");
                    foreach (var art in report.ArtifactHealth)
                    {
                        var icon = art.Status switch
                        {
                            HealthStatus.Healthy => "[green]✓[/]",
                            HealthStatus.Warning => "[yellow]⚠[/]",
                            _ => "[red]✗[/]"
                        };
                        AnsiConsole.MarkupLine($"  {icon} [bold]{Markup.Escape(art.Path)}[/] ({Markup.Escape(art.DawName)} {Markup.Escape(art.DetectedVersion ?? "Unknown")})");
                        foreach (var finding in art.Findings)
                        {
                            AnsiConsole.MarkupLine($"    [dim]•[/] {Markup.Escape(finding)}");
                        }
                    }

                    // 2. Dependencies & Reproducibility
                    AnsiConsole.MarkupLine("\n[bold underline]2. Dependency Health & Reproducibility[/]");
                    AnsiConsole.MarkupLine($"  Reproducibility Score: [bold]{report.ReproducibilityScore:F1}%[/]");

                    if (report.DependencyHealth.Count > 0)
                    {
                        var pluginDeps = report.DependencyHealth.Where(d => d.Category == "Plugin").ToList();
                        var assetDeps = report.DependencyHealth.Where(d => d.Category == "Asset").ToList();

                        if (pluginDeps.Count > 0)
                        {
                            AnsiConsole.MarkupLine("\n[bold cyan]Plugins (Channel Generators & Mixer Effects)[/]");
                            var pluginTable = new Table();
                            pluginTable.Border(TableBorder.Rounded);
                            pluginTable.AddColumn("Plugin");
                            pluginTable.AddColumn("Location");
                            pluginTable.AddColumn("Required");
                            pluginTable.AddColumn("Installed");
                            pluginTable.AddColumn("Status");

                            foreach (var dep in pluginDeps)
                            {
                                var statusMarkup = dep.Status switch
                                {
                                    Domain.Dependencies.BindingStatus.Verified => "[green]Verified[/]",
                                    Domain.Dependencies.BindingStatus.Mismatch => "[red]Mismatch[/]",
                                    Domain.Dependencies.BindingStatus.Missing => "[red]Missing[/]",
                                    _ => "[yellow]Unresolved[/]"
                                };

                                var requiredText = !string.IsNullOrWhiteSpace(dep.ExpectedVersion)
                                    ? $">= {Markup.Escape(dep.ExpectedVersion)}"
                                    : (dep.Requirement == Domain.Dependencies.DependencyRequirement.Required ? "Required" : "Optional");

                                var installedText = dep.DetectedVersion != null
                                    ? (dep.Status == Domain.Dependencies.BindingStatus.Mismatch
                                        ? $"[red]{Markup.Escape(dep.DetectedVersion)} (older)[/]"
                                        : $"[green]{Markup.Escape(dep.DetectedVersion)}[/]")
                                    : (dep.Status == Domain.Dependencies.BindingStatus.Verified
                                        ? "[green]Present[/]"
                                        : (dep.Status == Domain.Dependencies.BindingStatus.Missing ? "[red]Not found[/]" : "[yellow]Unresolved[/]"));

                                var locationText = !string.IsNullOrWhiteSpace(dep.Location)
                                    ? Markup.Escape(dep.Location)
                                    : "[dim]General[/]";

                                pluginTable.AddRow(Markup.Escape(dep.Name), locationText, requiredText, installedText, statusMarkup);
                            }
                            AnsiConsole.Write(pluginTable);

                            // Missing plugins brief summary
                            var missingOrUnresolved = pluginDeps
                                .Where(d => d.Status != Domain.Dependencies.BindingStatus.Verified)
                                .GroupBy(d => d.Name)
                                .ToList();

                            if (missingOrUnresolved.Count > 0)
                            {
                                AnsiConsole.MarkupLine("\n[bold red]Missing Plugins Summary:[/]");
                                foreach (var group in missingOrUnresolved)
                                {
                                    var locations = string.Join(", ", group.Select(g => g.Location ?? "General").Distinct());
                                    var statusLabel = group.Any(g => g.Status == Domain.Dependencies.BindingStatus.Mismatch)
                                        ? "[yellow]Version mismatch[/]"
                                        : "[red]Not installed[/]";
                                    AnsiConsole.MarkupLine($"  [red]✗[/] [bold]{Markup.Escape(group.Key)}[/] - {statusLabel} (Used in: [dim]{Markup.Escape(locations)}[/])");
                                }
                            }
                            else
                            {
                                AnsiConsole.MarkupLine("\n  [green]✓ All required plugins are installed and verified.[/]");
                            }
                        }

                        if (assetDeps.Count > 0)
                        {
                            AnsiConsole.MarkupLine("\n[bold cyan]Project Assets (Audio Samples & Recordings)[/]");
                            var assetTable = new Table();
                            assetTable.Border(TableBorder.Rounded);
                            assetTable.AddColumn("Asset");
                            assetTable.AddColumn("Required");
                            assetTable.AddColumn("Installed");
                            assetTable.AddColumn("Status");

                            foreach (var dep in assetDeps)
                            {
                                var statusMarkup = dep.Status switch
                                {
                                    Domain.Dependencies.BindingStatus.Verified => "[green]Verified[/]",
                                    Domain.Dependencies.BindingStatus.Mismatch => "[red]Mismatch[/]",
                                    Domain.Dependencies.BindingStatus.Missing => "[red]Missing[/]",
                                    _ => "[yellow]Unresolved[/]"
                                };

                                var requiredText = dep.Requirement == Domain.Dependencies.DependencyRequirement.Required ? "Required" : "Optional";
                                var installedText = dep.Status == Domain.Dependencies.BindingStatus.Verified ? "[green]Present[/]" : "[dim]-[/]";

                                assetTable.AddRow(Markup.Escape(dep.Name), requiredText, installedText, statusMarkup);
                            }
                            AnsiConsole.Write(assetTable);
                        }

                        var mismatches = report.DependencyHealth
                            .Where(d => d.Status == Domain.Dependencies.BindingStatus.Mismatch && !string.IsNullOrWhiteSpace(d.Details))
                            .ToList();
                        if (mismatches.Count > 0)
                        {
                            AnsiConsole.WriteLine();
                            foreach (var mis in mismatches)
                            {
                                AnsiConsole.MarkupLine($"  [yellow]![/] [bold]{Markup.Escape(mis.Name)}:[/] {Markup.Escape(mis.Details!)}");
                            }
                        }
                    }
                    else
                    {
                        AnsiConsole.MarkupLine("  [dim]No external dependencies discovered.[/]");
                    }

                    // 3. Environment
                    AnsiConsole.MarkupLine("\n[bold underline]3. Environment & DAW Installation[/]");
                    AnsiConsole.MarkupLine($"  [dim]OS:[/] {Markup.Escape(report.EnvironmentHealth.OperatingSystem)} ({report.EnvironmentHealth.Architecture})");
                    AnsiConsole.MarkupLine($"  [dim].NET:[/] {Markup.Escape(report.EnvironmentHealth.DotNetVersion)}");

                    if (report.EnvironmentHealth.DawInstallations.Count > 0)
                    {
                        foreach (var daw in report.EnvironmentHealth.DawInstallations)
                        {
                            AnsiConsole.MarkupLine($"  [green]✓[/] {Markup.Escape(daw.DawName)} ({Markup.Escape(daw.Version)}): [dim]{Markup.Escape(daw.ExecutablePath ?? "")}[/]");
                        }
                    }
                    else
                    {
                        AnsiConsole.MarkupLine("  [yellow]![/] No standard FL Studio installation detected.");
                    }

                    // Verdict
                    AnsiConsole.WriteLine();
                    if (report.IsHealthy)
                    {
                        AnsiConsole.MarkupLine("[green]✓ Repository is healthy and reproducible.[/]");
                    }
                    else
                    {
                        AnsiConsole.MarkupLine($"[red]✗ Repository has {report.BlockingIssuesCount} blocking issue(s).[/]");
                    }
                    AnsiConsole.WriteLine();
                }

                // Exit codes (FR-DOC-010)
                if (report.ArtifactHealth.Any(a => a.IsBlocking))
                {
                    Environment.ExitCode = 6;
                }
                else if (report.DependencyHealth.Any(d => d.IsBlocking))
                {
                    Environment.ExitCode = 5;
                }
                else
                {
                    Environment.ExitCode = 0;
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, doctorJsonOption, doctorDirOption);

        // --- dawvc fsck ---
        var fsckCommand = new Command("fsck", "Verify repository object graph and integrity without auto-repair");
        var fsckArtifactsOption = new Option<bool>("--artifacts", "Perform deep native adapter validation on project artifacts");
        var fsckJsonOption = new Option<bool>("--json", "Output integrity report as JSON");
        var fsckDirOption = new Option<string?>("--dir", "Repository directory");

        fsckCommand.AddOption(fsckArtifactsOption);
        fsckCommand.AddOption(fsckJsonOption);
        fsckCommand.AddOption(fsckDirOption);

        fsckCommand.SetHandler(async (artifacts, json, dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<FsckUseCase>();
                var report = await useCase.ExecuteAsync(new FsckRequest(repoDir, artifacts), response?.Token ?? default, response?.Progress);

                if (json)
                {
                    var jsonStr = JsonSerializer.Serialize(report, JsonOptions);
                    Console.WriteLine(jsonStr);
                }
                else
                {
                    AnsiConsole.MarkupLine("\n[bold]DAWVC Object Store & Graph Integrity Check (fsck)[/]\n");

                    var repo = report.RepositoryIntegrity;
                    AnsiConsole.MarkupLine($"Objects scanned: [bold]{repo.TotalObjectsScanned}[/] ([green]{repo.ValidObjectsCount} valid[/], [red]{repo.CorruptObjectsCount} corrupt[/], [red]{repo.MissingObjectsCount} missing[/], [yellow]{repo.OrphanObjectsCount} orphan[/])");

                    if (repo.Errors.Count > 0)
                    {
                        AnsiConsole.MarkupLine("\n[bold red]Repository Errors:[/]");
                        foreach (var err in repo.Errors)
                        {
                            AnsiConsole.MarkupLine($"  [red]✗[/] [{err.Code}] {Markup.Escape(err.Target)}: {Markup.Escape(err.Message)}");
                        }
                    }

                    if (repo.Warnings.Count > 0)
                    {
                        AnsiConsole.MarkupLine("\n[bold yellow]Warnings (Orphan objects):[/]");
                        foreach (var w in repo.Warnings)
                        {
                            AnsiConsole.MarkupLine($"  [yellow]![/] [{w.Code}] {Markup.Escape(w.Target)}: {Markup.Escape(w.Message)}");
                        }
                    }

                    if (report.ArtifactIntegrity != null)
                    {
                        var art = report.ArtifactIntegrity;
                        AnsiConsole.MarkupLine($"\nArtifacts validated: [bold]{art.ArtifactsScanned}[/] ([green]{art.ValidArtifactsCount} valid[/], [red]{art.FailedArtifactsCount} failed[/])");

                        if (art.Errors.Count > 0)
                        {
                            AnsiConsole.MarkupLine("\n[bold red]Artifact Validation Failures (AC-012):[/]");
                            foreach (var err in art.Errors)
                            {
                                AnsiConsole.MarkupLine($"  [red]✗[/] [{err.Code}] {Markup.Escape(err.Target)}: {Markup.Escape(err.Message)}");
                            }
                        }
                    }

                    AnsiConsole.WriteLine();
                    if (report.IsHealthy)
                    {
                        AnsiConsole.MarkupLine("[green]✓ Repository and object store integrity verified. Zero corruption detected.[/]");
                    }
                    else
                    {
                        AnsiConsole.MarkupLine("[red]✗ Integrity verification failed![/]");
                    }
                    AnsiConsole.WriteLine();
                }

                // Exit codes:
                // 4 if repository corruption
                // 6 if native adapter artifact validation failure
                // 0 if healthy
                if (!report.RepositoryIntegrity.IsIntact)
                {
                    Environment.ExitCode = 4;
                }
                else if (report.ArtifactIntegrity != null && !report.ArtifactIntegrity.IsIntact)
                {
                    Environment.ExitCode = 6;
                }
                else
                {
                    Environment.ExitCode = 0;
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, fsckArtifactsOption, fsckJsonOption, fsckDirOption);

        // --- dawvc remote ---
        var remoteCommand = new Command("remote", "Manage filesystem and dawvc:// SSH remotes and branch upstreams");
        var remoteDirOption = new Option<string?>("--dir", "Repository directory");
        remoteCommand.AddOption(remoteDirOption);

        var remoteAddCommand = new Command("add", "Add a remote repository");
        var remoteAddNameArg = new Argument<string>("name", "Name of the remote (e.g. origin)");
        var remoteAddUrlArg = new Argument<string>("url", "Repository path, network share or dawvc:// SSH URL");
        remoteAddCommand.AddArgument(remoteAddNameArg);
        remoteAddCommand.AddArgument(remoteAddUrlArg);
        remoteAddCommand.AddOption(remoteDirOption);

        remoteAddCommand.SetHandler(async (name, url, dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<RemoteUseCase>();
                var remote = await useCase.AddRemoteAsync(new RemoteAddRequest(repoDir, name, url), response?.Token ?? default);
                if (response is not null) { response.Set(remote); return; }
                AnsiConsole.MarkupLine($"[green]✓[/] Added remote '[yellow]{Markup.Escape(remote.Name.Value)}[/]' -> [cyan]{Markup.Escape(PathRedactor.Redact(remote.Url))}[/]");
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, remoteAddNameArg, remoteAddUrlArg, remoteDirOption);

        var remoteRemoveCommand = new Command("remove", "Remove a remote repository");
        remoteRemoveCommand.AddAlias("rm");
        var remoteRemoveNameArg = new Argument<string>("name", "Name of the remote to remove");
        remoteRemoveCommand.AddArgument(remoteRemoveNameArg);
        remoteRemoveCommand.AddOption(remoteDirOption);

        remoteRemoveCommand.SetHandler(async (name, dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<RemoteUseCase>();
                var removed = await useCase.RemoveRemoteAsync(new RemoteRemoveRequest(repoDir, name), response?.Token ?? default);
                if (response is not null) { response.Removed(name, removed); return; }
                if (removed)
                {
                    AnsiConsole.MarkupLine($"[green]✓[/] Removed remote '[yellow]{Markup.Escape(name)}[/]'");
                }
                else
                {
                    WriteError($"Remote '{name}' not found.", 1);
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, remoteRemoveNameArg, remoteDirOption);

        var remoteListCommand = new Command("list", "List configured remote repositories");
        remoteListCommand.AddOption(remoteDirOption);

        remoteListCommand.SetHandler(async (dir) =>
        {
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<RemoteUseCase>();
                var result = await useCase.ListRemotesAsync(new RemoteListRequest(repoDir), response?.Token ?? default);
                if (response is not null) { response.Set(result); return; }
                if (result.Remotes.Count == 0)
                {
                    AnsiConsole.MarkupLine("[dim]No remotes configured.[/]");
                    return;
                }

                foreach (var rem in result.Remotes)
                {
                    AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(rem.Name.Value)}[/]\t{Markup.Escape(PathRedactor.Redact(rem.Url))}");
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        }, remoteDirOption);

        var remoteTrackCommand = new Command("track", "Set the upstream remote branch for a local branch without contacting the host");
        var trackRemoteArg = new Argument<string>("name", "Configured remote name");
        var trackBranchArg = new Argument<string>("branch", "Remote branch name (may be created by a future push)");
        var trackLocalOption = new Option<string?>("--local-branch", "Local branch (default: active branch)");
        remoteTrackCommand.AddArgument(trackRemoteArg);
        remoteTrackCommand.AddArgument(trackBranchArg);
        remoteTrackCommand.AddOption(trackLocalOption);
        remoteTrackCommand.AddOption(remoteDirOption);
        remoteTrackCommand.SetHandler((InvocationContext invocation) =>
        {
            try
            {
                var parsed = invocation.ParseResult;
                var result = serviceProvider.GetRequiredService<RemoteUseCase>().TrackRemote(new TrackRemoteRequest(
                    ResolveRepoDirectory(parsed.GetValueForOption(remoteDirOption)),
                    parsed.GetValueForArgument(trackRemoteArg), parsed.GetValueForArgument(trackBranchArg),
                    parsed.GetValueForOption(trackLocalOption)), response?.Token ?? invocation.GetCancellationToken());
                if (response is not null) { response.Set(result); return; }
                AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(result.LocalBranch.Value)} tracks {Markup.Escape(result.RemoteName)}/{Markup.Escape(result.RemoteBranch.Value)}.");
            }
            catch (Exception) when (response is not null) { throw; }
            catch (ArgumentException ex) { invocation.ExitCode = 7; WriteError(ex.Message); }
            catch (OperationCanceledException) { invocation.ExitCode = 130; WriteError("Upstream configuration cancelled."); }
            catch (RepositoryBusyException ex) { invocation.ExitCode = 11; WriteError(ex.Message); }
            catch (WorkspaceRecoveryRequiredException ex) { invocation.ExitCode = 10; WriteError(ex.Message); }
            catch (Exception ex) { invocation.ExitCode = 1; WriteError(ex.Message); }
        });
        remoteCommand.AddCommand(remoteTrackCommand);

        remoteCommand.AddCommand(remoteAddCommand);
        remoteCommand.AddCommand(remoteRemoveCommand);
        remoteCommand.AddCommand(remoteListCommand);
        remoteCommand.SetHandler(async (dir) =>
        {
            var repoDir = ResolveRepoDirectory(dir);
            var useCase = serviceProvider.GetRequiredService<RemoteUseCase>();
            var result = await useCase.ListRemotesAsync(new RemoteListRequest(repoDir), response?.Token ?? default);
            if (response is not null) { response.Set(result); return; }
            if (result.Remotes.Count == 0)
            {
                AnsiConsole.MarkupLine("[dim]No remotes configured.[/]");
                return;
            }

            foreach (var rem in result.Remotes)
            {
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(rem.Name.Value)}[/]\t{Markup.Escape(PathRedactor.Redact(rem.Url))}");
            }
        }, remoteDirOption);

        // --- dawvc fetch ---
        var fetchCommand = new Command("fetch", "Download verified history and update tracking refs without changing working files");
        var fetchRemoteArg = new Argument<string?>("remote", "Remote name to fetch from (default: origin)") { Arity = ArgumentArity.ZeroOrOne };
        var fetchBranchArg = new Argument<string?>("branch", "Branch name to fetch (default: all branches)") { Arity = ArgumentArity.ZeroOrOne };
        var fetchDryRunOption = new Option<bool>("--dry-run", "Simulate fetch and calculate missing objects without modifying store");
        var fetchDirOption = new Option<string?>("--dir", "Repository directory");

        fetchCommand.AddArgument(fetchRemoteArg);
        fetchCommand.AddArgument(fetchBranchArg);
        fetchCommand.AddOption(fetchDryRunOption);
        fetchCommand.AddOption(fetchDirOption);

        fetchCommand.SetHandler(async (InvocationContext invocation) =>
        {
            var parsed = invocation.ParseResult;
            var remote = parsed.GetValueForArgument(fetchRemoteArg);
            var branch = parsed.GetValueForArgument(fetchBranchArg);
            var dryRun = parsed.GetValueForOption(fetchDryRunOption);
            var dir = parsed.GetValueForOption(fetchDirOption);
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<FetchUseCase>();
                var result = await useCase.ExecuteAsync(new FetchRequest(repoDir, remote, branch, dryRun), response?.Token ?? invocation.GetCancellationToken(), response?.Progress);
                if (response is not null) { response.Set(result); return; }

                if (result.IsDryRun)
                {
                    AnsiConsole.MarkupLine($"[yellow]Dry run:[/] Would fetch an estimated {result.ObjectsFetched} object(s) ({FormatBytes(result.BytesFetched)}) from remote [bold]{Markup.Escape(result.RemoteName)}[/].");
                }
                else
                {
                    AnsiConsole.MarkupLine($"[green]✓[/] Fetched from [bold]{Markup.Escape(result.RemoteName)}[/]: {result.ObjectsFetched} object(s) ({FormatBytes(result.BytesFetched)}).");
                    if (result.UpdatedRefs.Count == 0)
                        AnsiConsole.MarkupLine("  [dim]All remote branches already up to date.[/]");
                }
                foreach (var reference in result.UpdatedRefs)
                {
                    var oldTip = reference.OldCommit?.ToString()[..8] ?? "<new>";
                    var newTip = reference.NewCommit.ToString()[..8];
                    var action = result.IsDryRun ? "Would update " : "";
                    AnsiConsole.MarkupLine($"  {action}[cyan]{Markup.Escape(result.RemoteName)}/{Markup.Escape(reference.Branch.Value)}[/] [dim]{oldTip}..{newTip}[/]");
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RemoteException ex)
            {
                WriteError(ex.Message, 8);
            }
            catch (InvalidEnvelopeException ex)
            {
                WriteError($"Corrupt remote object (Exit Code 3): {ex.Message}", 3);
            }
            catch (PathSecurityException ex)
            {
                WriteError($"Security violation in remote snapshot (Exit Code 3): {ex.Message}", 3);
            }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (OperationCanceledException)
            {
                invocation.ExitCode = 130;
                WriteError("Synchronization cancelled. Inspect repository state before retrying; cancellation does not guarantee rollback.");
            }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        });

        // --- dawvc pull ---
        var pullCommand = new Command("pull", "Fetch and fast-forward the active branch and working files");
        var pullRemoteArg = new Argument<string?>("remote", "Remote name to pull from (default: configured upstream or origin)") { Arity = ArgumentArity.ZeroOrOne };
        var pullBranchArg = new Argument<string?>("branch", "Source branch (default: matching upstream or active branch name)") { Arity = ArgumentArity.ZeroOrOne };
        var pullForceOption = new Option<bool>("--force", "Force pull on a dirty workspace after creating a full recovery copy");
        var pullFfOnlyOption = new Option<bool>("--ff-only", () => true, "Refuse to merge and only allow fast-forward updates");
        var pullDryRunOption = new Option<bool>("--dry-run", "Simulate pull without modifying workspace or tracking branches");
        var pullDirOption = new Option<string?>("--dir", "Repository directory");

        pullCommand.AddArgument(pullRemoteArg);
        pullCommand.AddArgument(pullBranchArg);
        pullCommand.AddOption(pullForceOption);
        pullCommand.AddOption(pullFfOnlyOption);
        pullCommand.AddOption(pullDryRunOption);
        pullCommand.AddOption(pullDirOption);

        pullCommand.SetHandler(async (InvocationContext invocation) =>
        {
            var parsed = invocation.ParseResult;
            var remote = parsed.GetValueForArgument(pullRemoteArg);
            var branch = parsed.GetValueForArgument(pullBranchArg);
            var force = parsed.GetValueForOption(pullForceOption);
            var ffOnly = parsed.GetValueForOption(pullFfOnlyOption);
            var dryRun = parsed.GetValueForOption(pullDryRunOption);
            var dir = parsed.GetValueForOption(pullDirOption);
            try
            {
                var repoDir = ResolveRepoDirectory(dir);
                var useCase = serviceProvider.GetRequiredService<PullUseCase>();
                var result = await useCase.ExecuteAsync(new PullRequest(repoDir, remote, branch, force, ffOnly, dryRun), response?.Token ?? invocation.GetCancellationToken(), response?.Progress);
                if (response is not null) { response.Set(result); return; }

                if (result.IsDryRun)
                {
                    AnsiConsole.MarkupLine($"[yellow]Dry run:[/] {Markup.Escape(result.Message)}");
                    return;
                }

                if (result.State == SyncAncestryState.UpToDate)
                {
                    AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(result.Message)}");
                    return;
                }

                if (result.State == SyncAncestryState.LocalAhead)
                {
                    AnsiConsole.MarkupLine($"[yellow]![/] {Markup.Escape(result.Message)}");
                    return;
                }

                AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(result.Message)}");

                if (!string.IsNullOrEmpty(result.RecoveryDirectory))
                {
                    AnsiConsole.MarkupLine($"  [yellow]⚠ Recovery copy created:[/] [dim]{Markup.Escape(PathRedactor.Redact(result.RecoveryDirectory))}[/]");
                }

                if (result.MaterializedFiles.Count > 0)
                {
                    var sampleFiles = result.MaterializedFiles.Where(f => f.StartsWith("Samples/", StringComparison.OrdinalIgnoreCase) || f.StartsWith("Samples\\", StringComparison.OrdinalIgnoreCase)).ToList();
                    var otherFiles = result.MaterializedFiles.Except(sampleFiles).ToList();

                    foreach (var file in otherFiles.Take(5))
                    {
                        AnsiConsole.MarkupLine($"  [green]+[/] {Markup.Escape(file)}");
                    }
                    if (otherFiles.Count > 5)
                    {
                        AnsiConsole.MarkupLine($"  [dim]... and {otherFiles.Count - 5} more files[/]");
                    }

                    if (sampleFiles.Count > 0)
                    {
                        AnsiConsole.MarkupLine($"  [green]+[/] {sampleFiles.Count} audio sample(s) materialized in [cyan]'./Samples/'[/]");
                    }
                }

                if (result.DoctorSummary is not null)
                {
                    var doc = result.DoctorSummary;
                    AnsiConsole.MarkupLine($"  [dim]Reproducibility score:[/] [bold]{doc.ReproducibilityScore:P1}[/] ([green]{doc.InstalledPluginsCount}/{doc.RequiredPluginsCount}[/] plugins, [green]{doc.ResolvedAssetsCount}/{doc.ResolvedAssetsCount + doc.MissingAssetsCount}[/] samples)");
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (DirtyWorkspaceException ex)
            {
                WriteError($"Dirty working tree (Exit Code 4): {ex.Message}", 4);
                AnsiConsole.MarkupLine("[yellow]Remediation:[/] Commit or stash your changes before pulling, or use [bold]dawvc pull --force[/] to create a recovery copy.");
            }
            catch (RejectedNonFastForwardException ex)
            {
                WriteError(ex.Message, 9);
            }
            catch (RemoteException ex)
            {
                WriteError(ex.Message, 8);
            }
            catch (InvalidEnvelopeException ex)
            {
                WriteError($"Corrupt remote object (Exit Code 3): {ex.Message}", 3);
            }
            catch (PathSecurityException ex)
            {
                WriteError($"Security violation in remote snapshot (Exit Code 3): {ex.Message}", 3);
            }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (OperationCanceledException)
            {
                invocation.ExitCode = 130;
                WriteError("Synchronization cancelled. Inspect repository state before retrying; cancellation does not guarantee rollback.");
            }
            catch (Exception ex)
            {
                WriteError(ex.Message, 1);
            }
        });

        // --- dawvc push ---
        var pushCommand = new Command("push", "Publish committed history to a filesystem or dawvc:// SSH remote (fast-forward only)");
        var pushRemoteArg = new Argument<string?>("remote", "Destination remote (default: upstream or origin)") { Arity = ArgumentArity.ZeroOrOne };
        var pushBranchArg = new Argument<string?>("branch", "Branch to publish under the same name (default: active branch to its matching upstream or same name)") { Arity = ArgumentArity.ZeroOrOne };
        var pushDryRunOption = new Option<bool>("--dry-run", "Check write access and preview the push without publishing");
        var pushDirOption = new Option<string?>("--dir", "Repository directory");
        pushCommand.AddArgument(pushRemoteArg);
        pushCommand.AddArgument(pushBranchArg);
        pushCommand.AddOption(pushDryRunOption);
        pushCommand.AddOption(pushDirOption);
        pushCommand.SetHandler(async (InvocationContext invocation) =>
        {
            try
            {
                var parsed = invocation.ParseResult;
                var useCase = serviceProvider.GetRequiredService<PushUseCase>();
                var result = await useCase.ExecuteAsync(new PushRequest(
                    ResolveRepoDirectory(parsed.GetValueForOption(pushDirOption)),
                    parsed.GetValueForArgument(pushRemoteArg), parsed.GetValueForArgument(pushBranchArg),
                    parsed.GetValueForOption(pushDryRunOption)), response?.Token ?? invocation.GetCancellationToken(), response?.Progress);
                if (response is not null) { response.Set(result); return; }
                var action = result.IsDryRun ? "Would push" : "Pushed";
                var message = result.UpToDate ? $"Already up to date: {result.RemoteName}/{result.RemoteBranch.Value}."
                    : $"{action} {result.LocalBranch.Value} to {result.RemoteName}/{result.RemoteBranch.Value}: {result.ObjectsTransferred} object(s), {FormatBytes(result.BytesTransferred)} payload.";
                AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(PathRedactor.Redact(message))}");
            }
            catch (Exception) when (response is not null) { throw; }
            catch (PushNonFastForwardException ex) { invocation.ExitCode = 9; WriteError(ex.Message); }
            catch (RemoteException ex) { invocation.ExitCode = 8; WriteError(ex.Message); }
            catch (InvalidEnvelopeException ex) { invocation.ExitCode = 3; WriteError(ex.Message); }
            catch (PathSecurityException ex) { invocation.ExitCode = 3; WriteError(ex.Message); }
            catch (FileNotFoundException ex) { invocation.ExitCode = 3; WriteError(ex.Message); }
            catch (OperationCanceledException) { invocation.ExitCode = 130; WriteError("Push cancelled. If publication already finished, the destination may have advanced; inspect its branch before retrying."); }
            catch (ArgumentException ex) { invocation.ExitCode = 7; WriteError(ex.Message); }
            catch (NotSupportedException ex) { invocation.ExitCode = 8; WriteError(ex.Message); }
            catch (IOException ex) { invocation.ExitCode = 8; WriteError(ex.Message); }
            catch (UnauthorizedAccessException ex) { invocation.ExitCode = 8; WriteError(ex.Message); }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex) { invocation.ExitCode = 1; WriteError(ex.Message); }
        });

        // --- dawvc clone ---
        var cloneCommand = new Command("clone", "Copy a repository locally as a working project or bare repository");
        var cloneUrlArg = new Argument<string>("url", "Repository path, network share or dawvc:// SSH URL");
        var cloneDirArg = new Argument<string?>("directory", "Target directory (default: folder name derived from repository)") { Arity = ArgumentArity.ZeroOrOne };
        var cloneForceOption = new Option<bool>("--force", "Force clone into an existing directory");

        cloneCommand.AddArgument(cloneUrlArg);
        cloneCommand.AddArgument(cloneDirArg);
        cloneCommand.AddOption(cloneForceOption);
        var cloneBareOption = new Option<bool>("--bare", "Copy all branches and objects for hosting, without a working tree");
        cloneCommand.AddOption(cloneBareOption);

        cloneCommand.SetHandler(async (InvocationContext invocation) =>
        {
            try
            {
                var parsed = invocation.ParseResult;
                var useCase = serviceProvider.GetRequiredService<CloneUseCase>();
                var result = await useCase.ExecuteAsync(new CloneRequest(parsed.GetValueForArgument(cloneUrlArg),
                    parsed.GetValueForArgument(cloneDirArg), parsed.GetValueForOption(cloneForceOption),
                    parsed.GetValueForOption(cloneBareOption)), response?.Token ?? invocation.GetCancellationToken(), response?.Progress);
                if (response is not null) { response.Set(result); return; }

                AnsiConsole.MarkupLine($"[green]✓[/] Cloned project [bold]{Markup.Escape(result.ProjectName)}[/] into [cyan]{Markup.Escape(PathRedactor.Redact(result.TargetDirectory))}[/]");
                if (result.HeadCommit.HasValue)
                {
                    AnsiConsole.MarkupLine($"  [dim]Branch:[/] [yellow]{result.DefaultBranch.Value}[/] ([bold]{result.HeadCommit.Value.ToString()[..8]}[/])");
                }
                AnsiConsole.MarkupLine($"  Fetched {result.ObjectsFetched} object(s) ({FormatBytes(result.BytesFetched)})");

                if (result.MaterializedFiles.Count > 0)
                {
                    var sampleFiles = result.MaterializedFiles.Where(f => f.StartsWith("Samples/", StringComparison.OrdinalIgnoreCase) || f.StartsWith("Samples\\", StringComparison.OrdinalIgnoreCase)).ToList();
                    if (sampleFiles.Count > 0)
                    {
                        AnsiConsole.MarkupLine($"  [green]+[/] {sampleFiles.Count} audio sample(s) materialized in [cyan]'./Samples/'[/]");
                    }
                }

                if (result.DoctorSummary is not null)
                {
                    var doc = result.DoctorSummary;
                    AnsiConsole.MarkupLine($"  [dim]Reproducibility score:[/] [bold]{doc.ReproducibilityScore:P1}[/] ([green]{doc.InstalledPluginsCount}/{doc.RequiredPluginsCount}[/] plugins, [green]{doc.ResolvedAssetsCount}/{doc.ResolvedAssetsCount + doc.MissingAssetsCount}[/] samples)");
                }
            }
            catch (Exception) when (response is not null) { throw; }
            catch (RemoteException ex)
            {
                WriteError(ex.Message, 8);
            }
            catch (InvalidEnvelopeException ex)
            {
                WriteError($"Corrupt remote object (Exit Code 3): {ex.Message}", 3);
            }
            catch (PathSecurityException ex)
            {
                WriteError($"Security violation in remote snapshot (Exit Code 3): {ex.Message}", 3);
            }
            catch (OperationCanceledException) { invocation.ExitCode = 130; WriteError("Clone cancelled; inspect the destination before retrying."); }
            catch (ArgumentException ex) { invocation.ExitCode = 7; WriteError(ex.Message); }
            catch (RepositoryBusyException ex) { WriteError(ex.Message, 11); }
            catch (WorkspaceRecoveryRequiredException ex) { WriteError(ex.Message, 10); }
            catch (Exception ex) { invocation.ExitCode = 1; WriteError(ex.Message); }
        });

        // Chronologically ordered workflow:
        // 1. Getting started / Setup
        rootCommand.AddCommand(initCommand);
        rootCommand.AddCommand(cloneCommand);

        // 2. Daily development & staging
        rootCommand.AddCommand(statusCommand);
        rootCommand.AddCommand(scanCommand);
        rootCommand.AddCommand(addCommand);
        rootCommand.AddCommand(commitCommand);
        rootCommand.AddCommand(logCommand);

        // 3. Branching & navigation
        rootCommand.AddCommand(branchCommand);
        rootCommand.AddCommand(switchCommand);
        rootCommand.AddCommand(mergeCommand);
        rootCommand.AddCommand(checkoutCommand);

        // 4. Remote collaboration & synchronization
        rootCommand.AddCommand(remoteCommand);
        rootCommand.AddCommand(fetchCommand);
        rootCommand.AddCommand(pullCommand);
        rootCommand.AddCommand(pushCommand);

        // 5. Diagnostics, reproducibility & maintenance
        rootCommand.AddCommand(doctorCommand);
        rootCommand.AddCommand(bindCommand);
        rootCommand.AddCommand(fsckCommand);
        rootCommand.AddCommand(recoverCommand);

        var machine = new JsonResponse();
        machine.Register(rootCommand);
        if (JsonResponse.Requested(args))
        {
            response = machine;
            return await response.RunAsync(rootCommand, args);
        }

        Environment.ExitCode = 0;
        var parser = new CommandLineBuilder(rootCommand)
            .UseDefaults()
            .UseHelp(CliHelp.Configure)
            .Build();
        var exitCode = await parser.InvokeAsync(args);
        return exitCode != 0 ? exitCode : Environment.ExitCode;
    }

    private static void WriteError(string message, int? exitCode = null)
    {
        AnsiConsole.MarkupLine($"[bold red]Error:[/] {Markup.Escape(PathRedactor.Redact(message))}");
        if (exitCode.HasValue)
        {
            Environment.ExitCode = exitCode.Value;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private static string ResolveRepoDirectory(string? explicitDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            return Path.GetFullPath(explicitDir);
        }

        var found = FileSystemRepositoryContext.FindRoot(Directory.GetCurrentDirectory());
        if (found is null)
        {
            throw new RepositoryNotFoundException("Not a DAWVC repository (or any of the parent directories). Run 'dawvc init' first.");
        }

        return found;
    }
}
