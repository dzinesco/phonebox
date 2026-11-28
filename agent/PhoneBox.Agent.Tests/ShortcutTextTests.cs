using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Text sent with a run: only a key that asks for it and starts a program found on this computer takes one; the agent
/// hands it over in the program's environment (PBX_TEXT), never on the command line, at most 4 a second per key.
/// </summary>
public sealed class ShortcutTextTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phonebox-run-text-").FullName;
    private readonly PushStore _push;
    private readonly AudioControl _audio = new(() => null);

    public ShortcutTextTests() => _push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));

    public void Dispose()
    {
        _push.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    // a program every test machine has: the key starts it directly (the test hook records it instead of starting it)
    private static readonly string Prog = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";

    private static Shortcut Talk(string? args = "--say", string? cmd = null, bool text = true) =>
        new() { Id = "talk-" + Guid.NewGuid().ToString("N"), Label = "Talk", Cmd = cmd ?? Prog, Args = args, Text = text };

    private static string[] Argv(ProcessStartInfo psi) => [.. psi.ArgumentList];

    /// <summary>Runs the key for the phone and records what it would start, instead of starting it.</summary>
    private (IResult Result, List<ProcessStartInfo> Started) Run(Shortcut sc, string? text, bool hold = false, TextRateGate? gate = null, string? value = null)
    {
        var started = new List<ProcessStartInfo>();
        Shortcuts.TestStart.Value = started.Add;
        try { return (Program.RunShortcutForPhone(new AgentConfig { Shortcuts = [sc] }, sc.Id, NullLogger.Instance, _push, _audio, hold, value, null, text, gate ?? new TextRateGate()), started); }
        finally { Shortcuts.TestStart.Value = null; }
    }

    private static int Status(IResult r) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(r).StatusCode ?? 200;
    private static string Error(IResult r) =>
        JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsAssignableFrom<IValueHttpResult>(r).Value)).RootElement.GetProperty("error").GetString()!;

    // ---------------------------------------------------------------- settings

    [Fact]
    public void AKeyCanAskForTextInItsSettings()
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, """{ "shortcuts": [ { "id": "talk", "label": "Talk", "cmd": "/bin/sh", "text": true } ] }""");
        var store = new ConfigStore(path);
        Assert.True(Assert.Single(store.Get().Shortcuts).Text);
        Assert.Null(store.Save(JsonSerializer.Serialize(store.Get(), ConfigStore.WriteOpts)));
        Assert.True(Assert.Single(store.Get().Shortcuts).Text); // still there after a save
    }

    [Fact]
    public void AKeyThatAsksForNoTextTakesNoText()
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, """{ "shortcuts": [ { "id": "talk", "label": "Talk", "cmd": "/bin/sh" } ] }""");
        Assert.False(Assert.Single(new ConfigStore(path).Get().Shortcuts).Text);
    }

    // ---------------------------------------------------------------- where the text goes

    [Fact]
    public void TheTextReachesTheProgramInItsEnvironment()
    {
        var (r, started) = Run(Talk(), "hello there");
        Assert.Equal(200, Status(r));
        var psi = Assert.Single(started);
        Assert.Equal("PBX_TEXT", ShortcutTexts.Variable);
        Assert.Equal("hello there", psi.Environment[ShortcutTexts.Variable]);
        Assert.False(psi.UseShellExecute); // the program is started directly, so it has an environment of its own
    }

    [Fact]
    public void TheCommandLineCarriesNoPartOfTheText()
    {
        var (r, started) = Run(Talk("--say"), "rm -rf /");
        Assert.Equal(200, Status(r));
        var psi = Assert.Single(started);
        Assert.Equal(["--say"], Argv(psi));
        Assert.DoesNotContain("rm", psi.Arguments ?? "");
        Assert.All(psi.ArgumentList, arg => Assert.DoesNotContain("rm", arg));
    }

    [Fact]
    public async Task AProgramReallyGetsTheTextInItsEnvironment()
    {
        if (OperatingSystem.IsWindows()) return; // a shell script reads its environment; Unix only
        var script = Path.Combine(_dir, "record.sh");
        // fixed relative names in the key's working folder, so the temp path never enters the script's source; a separate
        // "done" file after the write, so no part of the text can pass for the end of the record
        File.WriteAllText(script, "#!/bin/sh\nprintf '%s' \"$PBX_TEXT\" > text.txt\n: > done\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var sc = Talk(null, script);
        sc.Cwd = _dir;
        Assert.Equal(200, Status(Program.RunShortcutForPhone(new AgentConfig { Shortcuts = [sc] }, sc.Id, NullLogger.Instance, _push, _audio, text: "hello there")));
        var done = Path.Combine(_dir, "done");
        for (var i = 0; i < 200 && !File.Exists(done); i++) await Task.Delay(25);
        Assert.True(File.Exists(done));
        Assert.Equal("hello there", File.ReadAllText(Path.Combine(_dir, "text.txt")));
    }

    [Fact]
    public void TheTextNeverReachesTheLog()
    {
        var sc = Talk();
        var log = new ListLogger<Program>();
        var started = new List<ProcessStartInfo>();
        Shortcuts.TestStart.Value = started.Add;
        try { Program.RunShortcutForPhone(new AgentConfig { Shortcuts = [sc] }, sc.Id, log, _push, _audio, text: "hello there"); }
        finally { Shortcuts.TestStart.Value = null; }
        Assert.Single(started);
        Assert.All(log.Lines, line => Assert.DoesNotContain("hello there", line));
    }

    [Fact]
    public void ARunWithoutTextLeavesTheVariableUnset()
    {
        var (r, started) = Run(Talk(), null);
        Assert.Equal(200, Status(r));
        Assert.False(Assert.Single(started).Environment.ContainsKey(ShortcutTexts.Variable));
    }

    // ---------------------------------------------------------------- refusals

    [Fact]
    public void AKeyThatAsksForNoTextRefusesIt()
    {
        var (r, started) = Run(Talk(text: false), "hello");
        Assert.Equal(400, Status(r));
        Assert.StartsWith("This shortcut takes no text.", Error(r));
        Assert.Empty(started);
    }

    [Theory]
    [InlineData("builtin:keys")]
    [InlineData("builtin:text")]
    [InlineData("builtin:macro")]
    public void ABuiltinKeyRefusesText(string cmd)
    {
        var sc = new Shortcut { Id = "k-" + Guid.NewGuid().ToString("N"), Label = "K", Cmd = cmd, Args = "ctrl+c", Text = true };
        var (r, started) = Run(sc, "hello");
        Assert.Equal(400, Status(r));
        Assert.StartsWith("This shortcut takes text only when it starts a program found on this computer.", Error(r));
        Assert.Empty(started);
    }

    [Fact]
    public void AToggleRefusesText()
    {
        var sc = Talk();
        sc.Toggle = true;
        sc.OffCmd = Prog;
        var (r, started) = Run(sc, "hello");
        Assert.Equal(400, Status(r));
        Assert.StartsWith("This shortcut takes text only when it starts a program found on this computer.", Error(r));
        Assert.Empty(started);
    }

    [Fact]
    public void AnAddressRefusesText()
    {
        var (r, started) = Run(Talk(cmd: "https://example.org/chat"), "hello");
        Assert.Equal(400, Status(r));
        Assert.StartsWith("This shortcut takes text only when it starts a program found on this computer.", Error(r));
        Assert.Empty(started);
    }

    [Fact]
    public void AFileRefusesText()
    {
        var doc = Path.Combine(_dir, "notes.txt");
        File.WriteAllText(doc, "x");
        var (r, started) = Run(Talk(cmd: doc), "hello");
        Assert.Equal(400, Status(r));
        Assert.StartsWith("This shortcut takes text only when it starts a program found on this computer.", Error(r));
        Assert.Empty(started);
    }

    [Fact]
    public void TextOverTheLimitIsRefused()
    {
        var (r, started) = Run(Talk(), new string('x', ShortcutTexts.MaxChars + 1));
        Assert.Equal(400, Status(r));
        Assert.Equal("The text must be at most 500 characters.", Error(r));
        Assert.Empty(started);
    }

    [Fact]
    public void TextOfTheLimitIsTaken()
    {
        var text = new string('x', ShortcutTexts.MaxChars);
        var (r, started) = Run(Talk(), text);
        Assert.Equal(200, Status(r));
        Assert.Equal(text, Assert.Single(started).Environment[ShortcutTexts.Variable]);
    }

    [Theory]
    [InlineData("hello\nworld")]
    [InlineData("hello\tworld")]
    [InlineData("hello\u0000world")]
    [InlineData("hello\u007fworld")]
    public void TextWithAControlCharacterIsRefused(string text)
    {
        var (r, started) = Run(Talk(), text);
        Assert.Equal(400, Status(r));
        Assert.Contains("control character", Error(r));
        Assert.DoesNotContain("hello", Error(r)); // the refusal says why, not what was sent
        Assert.Empty(started);
    }

    [Fact]
    public void ALongPressTakesNoText()
    {
        var (r, started) = Run(Talk(), "hello", hold: true);
        Assert.Equal(400, Status(r));
        Assert.Empty(started);
    }

    // ---------------------------------------------------------------- at most 4 a second

    [Fact]
    public void TheGateTakesFourTextsASecondPerKey()
    {
        long now = 0;
        var gate = new TextRateGate(() => now);
        var sc = Talk();
        for (var i = 0; i < TextRateGate.PerSecond; i++) { Assert.Equal(200, Status(Run(sc, "hi", gate: gate).Result)); now += 10; }
        var (r, started) = Run(sc, "hi", gate: gate);
        Assert.Equal(StatusCodes.Status429TooManyRequests, Status(r));
        Assert.Empty(started);
        Assert.Equal(200, Status(Run(Talk(), "hi", gate: gate).Result)); // another key has its own four
        now = 1000; // the first one is a second old
        Assert.Equal(200, Status(Run(sc, "hi", gate: gate).Result));
    }

    [Fact]
    public void KeysThatWentQuietAreForgotten()
    {
        long now = 0;
        var gate = new TextRateGate(() => now);
        // keys renamed or deleted one after another: their ids do not pile up
        for (var i = 0; i < 1000; i++) { Assert.True(gate.TryTake("old-" + i)); now += 100; Assert.True(gate.Tracked <= 33); }
        // a key still in use within its second keeps its count
        for (var i = 0; i < TextRateGate.PerSecond; i++) gate.TryTake("busy");
        for (var i = 0; i < 40; i++) gate.TryTake("other-" + i);
        Assert.False(gate.TryTake("busy"));
    }

    [Fact]
    public void RunsWithoutTextAreNotLimited()
    {
        long now = 0;
        var gate = new TextRateGate(() => now);
        var sc = Talk();
        for (var i = 0; i < 10; i++) Assert.Equal(200, Status(Run(sc, null, gate: gate).Result));
        Assert.True(gate.TryTake(sc.Id));
    }

    // ---------------------------------------------------------------- with a number

    [Fact]
    public void TheNumberStillArrivesAsItsOwnArgument()
    {
        var sc = Talk("--seek {value}");
        sc.Value = new() { Min = 0, Max = 100, Step = 1 };
        var (r, started) = Run(sc, "hello", value: "37");
        Assert.Equal(200, Status(r));
        var psi = Assert.Single(started);
        Assert.Equal(["--seek", "37"], Argv(psi));
        Assert.Equal("hello", psi.Environment[ShortcutTexts.Variable]);
    }

    [Fact]
    public void TheNumberArrivesOnItsOwnWhenNoTextIsSent()
    {
        var sc = Talk("--seek {value}");
        sc.Value = new() { Min = 0, Max = 100, Step = 1 };
        var (r, started) = Run(sc, null, value: "37");
        Assert.Equal(200, Status(r));
        var psi = Assert.Single(started);
        Assert.Equal(["--seek", "37"], Argv(psi));
        Assert.False(psi.Environment.ContainsKey(ShortcutTexts.Variable));
    }
}
