using System.Text.Encodings.Web;
using System.Text.Json;

namespace Uca.Core;

/// <summary>Append-only JSONL audit + metrics log, one file per day.</summary>
public sealed class Journal(string dir) : IDisposable
{
    static readonly JsonSerializerOptions Opts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    readonly Lock _lock = new();
    StreamWriter? _writer;
    string? _day;

    public string Directory => dir;

    public void Write(Dictionary<string, object?> entry)
    {
        entry["ts"] = DateTimeOffset.Now.ToString("O");
        var line = JsonSerializer.Serialize(entry, Opts);
        lock (_lock)
        {
            try
            {
                var day = DateTime.Now.ToString("yyyy-MM-dd");
                if (_writer is null || _day != day)
                {
                    _writer?.Dispose();
                    System.IO.Directory.CreateDirectory(dir);
                    _writer = new StreamWriter(Path.Combine(dir, day + ".jsonl"), append: true) { AutoFlush = true };
                    _day = day;
                }
                _writer.WriteLine(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* journaling must never break an action */ }
        }
    }

    public void Dispose()
    {
        lock (_lock) { _writer?.Dispose(); _writer = null; }
    }
}
