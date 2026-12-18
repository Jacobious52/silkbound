using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx.Logging;

namespace BossRule;

// The BepInEx listener sees messages from network threads as well as the Unity thread.
// Extract game diagnostics at the source, before any of the text goes on the wire.
internal sealed class DiagnosticLog : ILogListener {
    public static readonly DiagnosticLog Instance = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Queue<(double time, string text)> _lines = new();
    private static readonly Regex Wave = new(@"Arena wave made: [^\r\n]*? (\d+) \(current (\d+), from ([\w.:<>]+)");
    private static readonly Regex Contact = new(@"(?:Whale|Crew) contact local=(True|False) remote=(True|False) result=([A-Za-z0-9_]{1,32}) hp=(-?\d+)->(-?\d+)");
    private static readonly Regex Health = new(@"HealthManager Die was called on (host|client) entity");
    private static readonly Regex Collider = new(@"Collider of ([A-Za-z0-9 ()_-]{1,64}) enabled changed to: (True|False)");
    private static readonly Regex ExceptionType = new(@"^(?:[A-Za-z_][\w]*\.)*([A-Za-z_][\w]*Exception)\b");

    public void LogEvent(object sender, LogEventArgs args) {
        var text = args.Data as string;
        if (text == null) return;
        string? line = null;
        if (text.Contains("Arena wave made:")) {
            var m = Wave.Match(text);
            if (m.Success) line = $"Wave {m.Groups[1]} requested at wave {m.Groups[2]} via {m.Groups[3]}";
        } else if (text.Contains("[BossRule] Retrying BATTLE START for ")) {
            line = "Retried missed arena entry";
        } else if (text.Contains("Crew contact blocked before wave")) {
            line = "Crew contact blocked before wave";
        } else if (text.Contains("Whale contact local=") || text.Contains("Crew contact local=")) {
            var m = Contact.Match(text);
            if (m.Success) line = m.Value;
        } else if (text.Contains("HealthManager Die was called")) {
            var m = Health.Match(text);
            if (m.Success) line = $"Enemy death on {m.Groups[1]}";
        } else if (text.Contains(" enabled changed to:")) {
            var m = Collider.Match(text);
            if (m.Success) line = $"Collider {m.Groups[1]} enabled={m.Groups[2]}";
        } else if (args.Level == LogLevel.Error || args.Level == LogLevel.Fatal) {
            var m = ExceptionType.Match(text);
            line = m.Success ? m.Groups[1].Value : "Error (message omitted)";
        }
        if (line == null) return;
        lock (_lines) {
            if (_lines.Count == 128) _lines.Dequeue();
            _lines.Enqueue((_clock.Elapsed.TotalSeconds, line));
        }
    }

    public object[] Snapshot() {
        lock (_lines) {
            var now = _clock.Elapsed.TotalSeconds;
            return _lines.Select(l => (object)new { ago = Math.Round(now - l.time, 2), message = l.text }).ToArray();
        }
    }

    public void Dispose() { lock (_lines) _lines.Clear(); }
}
