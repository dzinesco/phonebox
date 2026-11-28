namespace PhoneBox.Agent;

/// <summary>
/// Text sent with a run: <c>POST /api/run/{id}?text=</c>. Only a key whose settings ask for text takes one, and only a
/// program the agent can find: the text goes into the program's environment (PBX_TEXT), never onto its command line,
/// so what the phone sent cannot add a word, a quote or a space of its own.
/// </summary>
public static class ShortcutTexts
{
    /// <summary>The environment variable the text is handed over in.</summary>
    public const string Variable = "PBX_TEXT";

    /// <summary>How long the text may be: a message, not a file.</summary>
    public const int MaxChars = 500;

    /// <summary>
    /// A key that may take text: one that asks for it and starts a program the agent can find. Not a builtin key and
    /// not an on / off key, whose off action would run without it.
    /// </summary>
    public static bool CanTake(Shortcut s) =>
        s.Text && !s.Toggle && ShortcutValues.Program(s.Cmd, s.Cwd) is not null;

    /// <summary>
    /// Checks the text sent for a key. On success the text is the agent's own, ready to hand over.
    /// </summary>
    /// <returns>Why the text is refused, in the agent's own words (no configured text, so the phone may show it), or null.</returns>
    public static string? Check(Shortcut s, string raw)
    {
        if (!s.Text) return "This shortcut takes no text. Only a key that asks for text in its settings takes one.";
        // the text goes into the program's environment, and only a program the agent starts itself has one: the
        // environment of a program opened through the shell cannot be set
        if (!CanTake(s))
            return "This shortcut takes text only when it starts a program found on this computer. The text goes into the program's environment, so a builtin key, an on / off key, an address, a file or a folder takes none.";
        if (raw.Length > MaxChars) return $"The text must be at most {MaxChars} characters.";
        // a control character (a line break, an escape) would end the text for the program or become a command of its own
        if (raw.Any(char.IsControl)) return "The text must not contain a control character, such as a line break.";
        return null;
    }
}

/// <summary>A text that passed <see cref="ShortcutTexts.Check"/>: the agent's own text, to hand over in the environment.</summary>
public sealed class CheckedText
{
    internal CheckedText(string text) => Text = text;
    public string Text { get; }
    // no ToString: the text must not turn up in a log line or in an error message
}

/// <summary>
/// At most <see cref="PerSecond"/> texts a second for each key, so a page that sends text in a loop cannot start
/// hundreds of programs. Runs without text are not limited here (they come from a tap).
/// </summary>
public sealed class TextRateGate(Func<long>? nowMs = null)
{
    public const int PerSecond = 4;
    public static TextRateGate Shared { get; } = new();

    private readonly Func<long> _now = nowMs ?? (() => Environment.TickCount64);
    // only ids of configured keys that passed the check get here; keys quiet for a second are dropped once there are
    // more than a few, so ids of keys renamed or deleted since don't stay
    private readonly Dictionary<string, Queue<long>> _runs = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private const int SweepAbove = 32;

    internal int Tracked { get { lock (_lock) return _runs.Count; } }

    /// <summary>Takes a slot for this key; false when it already ran <see cref="PerSecond"/> times in the last second.</summary>
    public bool TryTake(string id)
    {
        lock (_lock)
        {
            // read inside the lock: a time read before it could be queued after a later one and open an extra slot
            var now = _now();
            if (_runs.Count > SweepAbove)
                foreach (var quiet in _runs.Where(r => now - r.Value.Last() >= 1000).Select(r => r.Key).ToList()) _runs.Remove(quiet);
            if (!_runs.TryGetValue(id, out var times)) _runs[id] = times = new Queue<long>(PerSecond);
            while (times.Count > 0 && now - times.Peek() >= 1000) times.Dequeue();
            if (times.Count >= PerSecond) return false;
            times.Enqueue(now);
            return true;
        }
    }
}
