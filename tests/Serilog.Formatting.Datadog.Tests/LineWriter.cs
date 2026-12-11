using System.Text;

namespace Serilog.Formatting.Datadog.Tests;

internal sealed class LineWriter : TextWriter
{
    private readonly StringBuilder _pending = new();

    public List<string> Lines { get; } = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        lock (_pending)
        {
            if (value == '\n')
            {
                Lines.Add(_pending.ToString());
                _pending.Clear();
                return;
            }
            _pending.Append(value);
        }
    }

    public override void Write(string? value)
    {
        if (value is null) return;
        lock (_pending)
        {
            foreach (var c in value) Write(c);
        }
    }
}
