using System.CommandLine;
using System.CommandLine.Builder;
using System.CommandLine.Parsing;
using System.Text.Json;

using DawVcs.Application.Commits;
using DawVcs.Application.Exceptions;
using DawVcs.Domain.Remotes;
using DawVcs.Domain.Repositories;
using DawVcs.Domain.Storage;

namespace DawVcs.Cli;

internal sealed class RepositoryNotFoundException(string message) : InvalidOperationException(message);

internal sealed partial class JsonResponse
{
    private sealed record Error(string Code, string Message)
    {
        public string RecoveryAction => Code switch
        {
            "REPOSITORY_BUSY" => "retryLater",
            "RECOVERY_REQUIRED" or "RECOVERY_FAILED" => "inspectRecovery",
            "INVALID_ARGUMENT" => "checkArguments",
            "DIRTY_WORKSPACE" => "reviewChanges",
            "MISSING_DEPENDENCY" => "inspectDependencies",
            "OBJECT_CORRUPT" => "checkIntegrity",
            "NON_FAST_FORWARD" => "fetchAndCompare",
            "REMOTE_UNAVAILABLE" or "REMOTE_ERROR" => "checkRemote",
            "ACCESS_DENIED" => "checkPermissions",
            _ => "inspectState"
        };
    }

    private sealed record Warning(string Code, string Message);
    private sealed record Envelope(int SchemaVersion, string Command, bool Success, int ExitCode, object? Data, Error? Error,
        IReadOnlyList<Warning> Warnings, IReadOnlyCollection<string> PublishedChanges, bool PublicationUncertain);
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private object? _data;

    private readonly List<Warning> _warnings = [];
    private readonly Option<bool> _json = new("--json", "Write one schema v1 JSON response to stdout");
    private readonly Option<bool> _events = new("--progress-json", "Emit NDJSON progress on stderr (requires --json)");
    private readonly Option<bool> _cancel = new("--cancel-stdin", "Read cancel followed by newline from redirected stdin (requires --json)");

    public CancellationToken Token { get; private set; }
    public JsonProgress? Progress { get; private set; }

    public void Register(RootCommand root)
    {
        foreach (var command in root.Subcommands)
        {
            if (command.Name == "serve") continue;
            if (command.Name is not ("doctor" or "fsck")) command.AddGlobalOption(_json);
            command.AddGlobalOption(_events);
            command.AddGlobalOption(_cancel);
        }
    }

    public static bool Requested(string[] args)
    {
        if (args.FirstOrDefault() == "serve") return false;
        var legacy = args.FirstOrDefault() is "doctor" or "fsck";
        return args.TakeWhile(a => a != "--").Any(a => a.Split(['=', ':'], 2)[0] switch
        {
            "--progress-json" or "--cancel-stdin" => true,
            "--json" => !legacy,
            _ => false
        });
    }

    private void Warn(string code, string message)
    {
        _warnings.Add(new Warning(code, message));
        Progress?.Warn(code, message);
    }

    public async Task<int> RunAsync(RootCommand root, string[] args)
    {
        var command = "unknown";
        try
        {
            // Skip help, suggestions and exception rendering middleware on the machine channel.
            var parsed = new CommandLineBuilder(root).Build().Parse(args);
            var selected = parsed.CommandResult.Command;
            if (selected != root)
                command = selected.Parents.Any(p => p.Name == "remote") ? "remote " + selected.Name : selected.Name;
            var legacy = command is "doctor" or "fsck";
            var option = legacy ? selected.Options.OfType<Option<bool>>().Single(o => o.Name == "json") : _json;
            // A missing string value (e.g. commit -m --json) can consume the flag.
            // Verify binding before invoking any potentially mutating handler.
            if (selected == root || parsed.Errors.Count != 0 || parsed.UnmatchedTokens.Count != 0
                || !parsed.GetValueForOption(option)
                || (args.Contains("--cancel-stdin") && !parsed.GetValueForOption(_cancel))
                || (args.Contains("--progress-json") && !parsed.GetValueForOption(_events))
                || (parsed.GetValueForOption(_cancel) && !Console.IsInputRedirected))
                return Write(command, 1, new Error("INVALID_ARGUMENT", "Check command arguments and required options."));

            if (command is not ("init" or "scan" or "clone") &&
                selected.Options.OfType<Option<string>>().FirstOrDefault(o => o.Name == "dir") is { } directory &&
                parsed.GetValueForOption(directory) is { } path &&
                !Directory.Exists(Path.Combine(path, ".dawvc")))
                throw new RepositoryNotFoundException("No repository at the supplied root.");

            using var cancellation = new ProcessCancellation(parsed.GetValueForOption(_cancel));
            Token = cancellation.Token;
            Progress = new JsonProgress(command, parsed.GetValueForOption(_events) ? Console.Error : null);
            Progress.Boundary("started");
            Token.ThrowIfCancellationRequested();
            await parsed.InvokeAsync();
            if (legacy)
            {
                Progress.Boundary("completed");
                return Environment.ExitCode;
            }
            if (_data is null)
                return Write(command, 1, new Error("COMMAND_FAILED", "No result was returned."));
        }
        catch (NothingToCommitException)
        {
            _data = new { created = false };
        }
        catch (Exception ex)
        {
            if (command == "recover" && ex is OperationCanceledException)
                Warn("INSPECT_RECOVERY", "Inspect pending transactions before retrying recovery.");
            if (Progress?.Published.Count > 0)
                Warn("CHANGES_PUBLISHED", "Changes were published before the operation stopped. Refresh state before retrying.");
            if (Progress?.PushPending == true)
                Warn("PUBLICATION_UNCERTAIN", "Inspect the destination branch before retrying.");
            var (exit, code, message) = Classify(command, ex);
            return Write(command, exit, new Error(code, message));
        }

        if (Token.IsCancellationRequested)
            Warn("CANCELLATION_TOO_LATE", "The operation completed before cancellation could take effect.");
        return Write(command, 0, null);
    }

    private int Write(string command, int exit, Error? error)
    {
        Progress?.Boundary(exit switch { 0 => "completed", 130 => "cancelled", _ => "failed" });
        var envelope = new Envelope(1, command, exit == 0, exit, error is null ? _data : null, error,
            _warnings, Progress?.Published ?? [], Progress?.PushPending == true);
        Console.WriteLine(JsonSerializer.Serialize(envelope, Options));
        return exit;
    }

    // Never echo exception text, process arguments, transport details or local paths.
    private static (int, string, string) Classify(string command, Exception exception) => exception switch
    {
        RepositoryNotFoundException => (1, "NOT_A_REPOSITORY", "No repository found."),
        RepositoryBusyException => (11, "REPOSITORY_BUSY", "Another operation holds the repository lock."),
        WorkspaceRecoveryRequiredException => (10, "RECOVERY_REQUIRED", "Inspect pending transactions with recover."),
        OperationCanceledException => (130, "OPERATION_CANCELLED", "Operation cancelled. Inspect state before retrying."),
        DirtyWorkspaceException => (command is "checkout" or "switch" ? 7 : 4, "DIRTY_WORKSPACE", "The working tree contains uncommitted changes."),
        IncompleteDependencyException => (5, "MISSING_DEPENDENCY", "Required dependencies are incomplete."),
        CheckoutStagingException => (command == "merge" ? 3 : 7, "STAGING_CONFLICT", "Unable to stage the checkout."),
        RepositoryStateChangedException => (7, "STATE_CHANGED", "Refresh repository state before retrying."),
        PushNonFastForwardException or RejectedNonFastForwardException => (9, "NON_FAST_FORWARD", "The update is not a fast-forward."),
        TimeoutException => (1, "TIMEOUT", "The operation timed out."),
        RemoteUnavailableException => (8, "REMOTE_UNAVAILABLE", "The remote could not be reached."),
        IncompleteRollbackException => (10, "RECOVERY_REQUIRED", "Rollback was incomplete. Preserve local recovery data."),
        RemoteException => (8, "REMOTE_ERROR", "Remote operation failed."),
        InvalidEnvelopeException => (3, "OBJECT_CORRUPT", "Object validation failed."),
        PathSecurityException => (3, "UNSAFE_PATH", "Path validation failed."),
        FileNotFoundException when command is "merge" or "push" => (3, "FILE_NOT_FOUND", "Required file was not found."),
        UnauthorizedAccessException => (command == "push" ? 8 : 1, "ACCESS_DENIED", "Access denied."),
        IOException or NotSupportedException when command == "push" => (8, "TRANSFER_FAILED", "Could not complete the transfer."),
        ArgumentException or FormatException => (command is "init" or "merge" or "remote track" or "clone" or "push" ? 7 : 1,
            "INVALID_ARGUMENT", "Invalid argument or option combination."),
        _ when command == "recover" => (10, "RECOVERY_FAILED", "Recovery failed. Retain the transaction."),
        _ => (1, "COMMAND_FAILED", "The command failed. Check repository state and parameters.")
    };
}
