using System.CommandLine;
using System.CommandLine.Help;

namespace DawVcs.Cli;

internal static class CliHelp
{
    public static void Configure(HelpContext context)
    {
        // Keep the overview compact. Each command's usage shows its exact argument arity.
        if (context.Command is RootCommand)
        {
            foreach (var command in context.Command.Subcommands)
                context.HelpBuilder.CustomizeSymbol(command, firstColumnText: _ => command.Name);
        }
        context.HelpBuilder.CustomizeLayout(_ => HelpBuilder.Default.GetLayout().Append(WriteGuide));
    }

    private static void WriteGuide(HelpContext context)
    {
        var command = context.Command;
        var topic = command is RootCommand ? "root" : command.Name;
        if (command.Parents.Any(parent => parent.Name == "remote"))
            topic = "remote " + topic;

        var guide = topic switch
        {
            "root" => """
                Machine output
                  dawvc status --json   Versioned JSON (see Docs/CLI_JSON.md)
                  dawvc fetch --json --progress-json   NDJSON on stderr
                  Use --cancel-stdin with --json to request cancellation over a pipe.
                  doctor and fsck retain their diagnostic reports.

                Getting started
                  dawvc init --primary Song.flp
                  dawvc clone dawvc://alice@studio/projects/song Song
                  dawvc <command> --help

                Hosting
                  Use any compatible DAWVC host over SSH, including your own PC or NAS.
                  See dawvc remote --help for client setup and dawvc serve --help for hosting.
                """,
            "serve" => """
                Host setup
                  Create a bare repository on the host from an existing project.
                  dawvc init --bare --from /mnt/music/Song --dir /srv/dawvc/song

                  Map projects/song to /srv/dawvc/song in the host policy.
                  Listed aliases allow reads. AllowPush defaults to false.
                  Configure OpenSSH to run this forced command with absolute paths:
                  /usr/local/bin/dawvc serve --config /etc/dawvc/serve.json

                  SSH authenticates the user. The receiver speaks v1 and v2 over
                  binary stdin/stdout and exits when the session ends.
                """,
            "init" => """
                Examples
                  dawvc init --primary Song.flp
                  dawvc init --bare --from ./Song --dir ./Song-host

                  A bare init preserves repository identity and starts without history.
                  Use clone --bare to include history. See dawvc serve --help for SSH setup.
                """,
            "clone" => """
                Examples
                  dawvc clone dawvc://alice@studio/projects/song Song
                  dawvc clone ./Song ./Song-host --bare

                  Clone needs read access. Verify the SSH host key and load your key
                  before connecting. A bare clone has no working files.
                """,
            "remote" => """
                SSH setup
                  dawvc remote add studio dawvc://alice@studio:2222/projects/song
                  dawvc remote track studio main
                  dawvc fetch studio
                  dawvc push --dry-run

                  Any compatible DAWVC host can serve the repository alias.
                  Protocol v2 reports permissions, features and limits. The CLI retries
                  with v1 only after an explicit v1 incompatible reply to the v2 hello.
                  Access denial never triggers a retry.
                """,
            "remote add" => """
                Examples
                  dawvc remote add studio dawvc://alice@studio:2222/projects/song
                  dawvc remote add backup /mnt/music/Song-host

                  SSH uses port 22 by default. The host assigns the repository alias.
                  Use a verified host key and SSH key authentication. Omit passwords.
                """,
            "remote track" => """
                Example
                  dawvc remote track studio main --local-branch mix

                  This sets the default Push and Pull target for mix locally.
                  Fetch still defaults to origin. Use dawvc fetch studio for this remote.
                """,
            "remote list" => "Example\n  dawvc remote list",
            "remote remove" => "Example\n  dawvc remote remove studio",
            "fetch" => """
                Examples
                  dawvc fetch studio --dry-run
                  dawvc fetch studio main

                  Read access is sufficient. The preview contacts the host without
                  updating tracking refs or downloading blob bodies.
                """,
            "pull" => """
                Examples
                  dawvc pull --dry-run
                  dawvc pull studio main

                  Read access is sufficient. Preview before updating working files.
                  If histories diverge, fetch and inspect them before using dawvc merge.
                """,
            "push" => """
                Examples
                  dawvc push studio main --dry-run
                  dawvc push studio main

                  Both commands require write access and push validation.
                  A preview does not reserve the branch. After a lost acknowledgement,
                  fetch and inspect the remote tip before retrying.
                """,
            "merge" => """
                Example
                  dawvc fetch studio main
                  dawvc merge studio/main --take incoming -m "Keep studio snapshot"

                  This joins both histories locally using the complete incoming snapshot.
                  Use --take local to keep your snapshot instead. Publish with push.
                """,
            _ => null
        };
        if (guide is null) return;
        if (command.Subcommands.Count > 0) context.Output.WriteLine();
        context.Output.WriteLine(guide);
    }
}
