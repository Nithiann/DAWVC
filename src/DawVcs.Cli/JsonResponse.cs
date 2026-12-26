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
    private sealed record Error(string Code, string Message);
    private sealed record Envelope(int SchemaVersion, string Command, bool Success, int ExitCode, object? Data, Error? Error);
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private object? _data;

    public static Option<bool> Register(RootCommand root)
    {
        var option = new Option<bool>("--json", "Write one schema v1 JSON response to stdout");
        foreach (var command in root.Subcommands)
        {
            if (command.Name is not ("doctor" or "fsck" or "serve"))
                command.AddGlobalOption(option);
        }
        return option;
    }

    public static bool Requested(string[] args) =>
        args.FirstOrDefault() is not ("doctor" or "fsck" or "serve")
        && args.TakeWhile(a => a != "--").Any(a => a == "--json" || a.StartsWith("--json=", StringComparison.Ordinal)
            || a.StartsWith("--json:", StringComparison.Ordinal));

    public async Task<int> RunAsync(RootCommand root, Option<bool> option, string[] args)
    {
        var command = "unknown";
        try
        {
            // Skip help, suggestions and exception rendering middleware on the machine channel.
            var parsed = new CommandLineBuilder(root).Build().Parse(args);
            var selected = parsed.CommandResult.Command;
            if (selected != root)
                command = selected.Parents.Any(p => p.Name == "remote") ? "remote " + selected.Name : selected.Name;
            // A missing string value (e.g. commit -m --json) can consume the flag.
            // Verify binding before invoking any potentially mutating handler.
            if (selected == root || parsed.Errors.Count != 0 || parsed.UnmatchedTokens.Count != 0
                || !parsed.GetValueForOption(option))
                return Write(command, 1, new Error("INVALID_ARGUMENT", "Check command arguments and required options."));

            if (command is not ("init" or "scan" or "clone") &&
                selected.Options.OfType<Option<string>>().FirstOrDefault(o => o.Name == "dir") is { } directory &&
                parsed.GetValueForOption(directory) is { } path &&
                !Directory.Exists(Path.Combine(path, ".dawvc")))
                throw new RepositoryNotFoundException("No repository at the supplied root.");

            await parsed.InvokeAsync();
            if (_data is null)
                return Write(command, 1, new Error("COMMAND_FAILED", "No result was returned."));
        }
        catch (NothingToCommitException)
        {
            _data = new { created = false };
        }
        catch (Exception ex)
        {
            var (exit, code, message) = Classify(command, ex);
            return Write(command, exit, new Error(code, message));
        }

        return Write(command, 0, null);
    }

    private int Write(string command, int exit, Error? error)
    {
        var envelope = new Envelope(1, command, exit == 0, exit, error is null ? _data : null, error);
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
