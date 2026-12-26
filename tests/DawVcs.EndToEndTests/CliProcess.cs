using System.Diagnostics;

using FluentAssertions;

namespace DawVcs.EndToEndTests;

internal static class CliProcess
{
    internal static async Task<(int Code, string Output)> RunAsync(params string[] args)
    {
        var (code, output, error) = await CaptureAsync(args);
        return (code, output + error);
    }

    internal static async Task<(int Code, string Output, string Error)> CaptureAsync(params string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true }
        };
        process.StartInfo.ArgumentList.Add(typeof(DawVcs.Cli.Program).Assembly.Location);
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start().Should().BeTrue();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) { process.Kill(true); process.WaitForExit(); } }
        return (process.ExitCode, await output, await error);
    }
}
