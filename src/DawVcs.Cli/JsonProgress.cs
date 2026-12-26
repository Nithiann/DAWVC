using System.Diagnostics;
using System.Text.Json;

using DawVcs.Application.Common;

namespace DawVcs.Cli;

// Inline delivery preserves ordering with publication and the final response.
// Keep tracking publication even when stderr progress is disabled.
internal sealed class JsonProgress(string command, TextWriter? output) : IProgress<OperationProgress>
{
    private readonly HashSet<OperationStage> _started = [];
    private readonly HashSet<OperationStage> _finished = [];
    private readonly HashSet<string> _published = [];
    private readonly Stopwatch _interval = Stopwatch.StartNew();
    private readonly Lock _gate = new();
    private TextWriter? _output = output;

    public IReadOnlyCollection<string> Published => _published;
    public bool PushPending { get; private set; }

    public void Report(OperationProgress value)
    {
        lock (_gate)
        {
            if (value.Published is { } change)
                _published.Add(JsonNamingPolicy.CamelCase.ConvertName(change.ToString()));
            if (command == "push" && value.Stage == OperationStage.UpdatingReferences)
                PushPending = true;
            if (value.Published == PublishedChange.RemoteBranch) PushPending = false;
            if (_output is null || value.Stage == OperationStage.Completed) return;

            // Bound even alternating transfer/promotion phases on large repositories.
            var first = _started.Add(value.Stage);
            var last = (value.Completed == value.Total ||
                (value.TotalObjects.HasValue && value.ObjectsProcessed == value.TotalObjects)) && _finished.Add(value.Stage);
            if (!first && !last && _interval.ElapsedMilliseconds < 100) return;
            _interval.Restart();
            Emit(JsonNamingPolicy.CamelCase.ConvertName(value.Stage.ToString()), value);
        }
    }

    public void Boundary(string phase) => Emit(phase, null);

    private void Emit(string phase, OperationProgress? value)
    {
        if (_output is null) return;
        var bytes = value?.Unit == OperationProgressUnit.Bytes;
        Write(new
        {
            schemaVersion = 1,
            type = "progress",
            command,
            phase,
            unit = value?.Stage switch
            {
                OperationStage.CheckingCache or OperationStage.HashingFiles or OperationStage.StagingFiles or OperationStage.PublishingFiles => "files",
                OperationStage.VerifyingObjects when command == "recover" => "files",
                OperationStage.VerifyingObjects => "objects",
                OperationStage.TransferringObjects or OperationStage.PromotingObjects or OperationStage.WritingObjects => "objects",
                _ => "items"
            },
            completed = bytes ? value?.ObjectsProcessed : value?.Completed ?? 0,
            total = bytes ? value?.TotalObjects : value?.Total,
            bytesProcessed = bytes ? value?.Completed : value?.BytesProcessed,
            totalBytes = bytes ? value?.TotalBytes ?? value?.Total : value?.TotalBytes
        });
    }

    public void Warn(string code, string message) =>
        Write(new { schemaVersion = 1, type = "warning", command, code, message });

    private void Write(object record)
    {
        try { _output?.WriteLine(JsonSerializer.Serialize(record)); }
        catch (IOException) { _output = null; }
    }
}
