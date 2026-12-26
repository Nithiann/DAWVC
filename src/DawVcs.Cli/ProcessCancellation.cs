using System.Runtime.InteropServices;

namespace DawVcs.Cli;

// One invocation owns the process. A blocked stdin read must never hold up exit.
internal sealed class ProcessCancellation : IDisposable
{
    private readonly CancellationTokenSource _source = new();
    private readonly PosixSignalRegistration? _terminate;

    public CancellationToken Token => _source.Token;

    public ProcessCancellation(bool readInput)
    {
        if (!OperatingSystem.IsWindows())
            _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                Request();
            });
        Console.CancelKeyPress += Cancel;
        if (readInput)
            new Thread(ReadRequest) { IsBackground = true, Name = "DAWVC cancellation" }.Start();
    }

    private void Cancel(object? sender, ConsoleCancelEventArgs args)
    {
        args.Cancel = true;
        Request();
    }

    private void ReadRequest()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            foreach (var b in "cancel"u8)
                if (input.ReadByte() != b) return;
            var end = input.ReadByte();
            if (end == '\r') end = input.ReadByte();
            if (end == '\n') Request();
        }
        catch (IOException) { /* A closed control pipe is not cancellation. */ }
    }

    private void Request()
    {
        try { _source.Cancel(); }
        catch (ObjectDisposedException) { /* The operation has already returned. */ }
    }

    public void Dispose()
    {
        Console.CancelKeyPress -= Cancel;
        _terminate?.Dispose();
        _source.Dispose();
    }
}
