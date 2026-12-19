using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// Runs a generated DOS executable under DOSBox (headless-ish) and captures the
/// output the program wrote to stdout via DOS redirection. Tests using this
/// helper are skipped when no DOSBox is available.
/// </summary>
public static class DosBoxRunner {

  public static string? Executable { get; } = Locate();
  private static string? MmxExecutable { get; } = LocateMmx();

  private static string? Locate() {
    var env = Environment.GetEnvironmentVariable("DOSBOX_EXE");
    if (!string.IsNullOrEmpty(env) && File.Exists(env))
      return env;

    var repoRoot = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));
    var local = Path.Combine(repoRoot, "tools", "dosbox");
    if (Directory.Exists(local))
      foreach (var candidate in Directory.EnumerateFiles(local, "dosbox.exe", SearchOption.AllDirectories))
        return candidate;

    return null;
  }

  private static string? LocateMmx() {
    var env = Environment.GetEnvironmentVariable("DOSBOX_MMX_EXE");
    return !string.IsNullOrEmpty(env) && File.Exists(env) ? env : null;
  }


  /// <summary>
  /// The ways of starting the emulator with nobody looking. A null value REMOVES the variable, so
  /// each candidate is a complete statement about the environment rather than an edit to whatever
  /// the caller happened to export.
  ///
  /// <para>
  /// Every candidate removes DISPLAY, and that is the whole design rather than tidiness. "Headless"
  /// cannot be established by looking for an error message, because the way this goes wrong is that
  /// the emulator starts perfectly - on the user's desktop. A probe reading stderr for an abort
  /// cannot tell that apart from success, and twice reported a configuration as working while it
  /// opened a window per test on a machine somebody was using. With DISPLAY unset, no window is
  /// POSSIBLE, so "it ran" is proof of the property being claimed.
  /// </para>
  ///
  /// <para>
  /// The two dummy-driver entries are ALTERNATIVES, and setting both names at once is not a safe
  /// way to cover both: SDL2 reads SDL_VIDEODRIVER, SDL3 reads SDL_VIDEO_DRIVER, and sdl2-compat -
  /// which re-implements the SDL2 ABI over SDL3, so an unchanged emulator binary can find either
  /// underneath it - honours the SDL2 name by selecting SDL2's dummy driver, which has no OpenGL
  /// and aborts. Belt and braces is a WORSE configuration here than either belt alone.
  /// </para>
  /// </summary>
  private static readonly (string Label, (string Name, string? Value)[] Vars)[] _candidates = [
    ("SDL2's dummy video driver", [("SDL_VIDEODRIVER", "dummy"), ("SDL_VIDEO_DRIVER", null), ("DISPLAY", null)]),
    ("SDL3's dummy video driver", [("SDL_VIDEO_DRIVER", "dummy"), ("SDL_VIDEODRIVER", null), ("DISPLAY", null)]),
    ("SDL's offscreen video driver", [("SDL_VIDEODRIVER", "offscreen"), ("SDL_VIDEO_DRIVER", "offscreen"), ("DISPLAY", null)]),
    ("no display at all", [("SDL_VIDEODRIVER", null), ("SDL_VIDEO_DRIVER", null), ("DISPLAY", null)]),
  ];

  /// <summary>Set to opt in to letting the emulator use the desktop when no headless way works.</summary>
  private const string _ALLOW_DISPLAY = "PBC_ALLOW_DISPLAY";

  /// <summary>
  /// How to start the emulator so that nothing appears on screen, or null when there is no such way.
  ///
  /// <para>
  /// Null does NOT fall back to the user's display. An emulator that cannot run headless is a
  /// missing capability of this host, the same kind of thing as the emulator being absent, and the
  /// execution tests skip for it - because the alternative is a suite that takes over the desktop
  /// of whoever runs it, several hundred windows deep, as an unannounced consequence of a library
  /// upgrade. <see cref="_ALLOW_DISPLAY"/> opts back in for anyone who does not mind.
  /// </para>
  /// </summary>
  private static readonly Lazy<(string Label, (string Name, string? Value)[] Vars)?> _headless = new(() => FindHeadless(Executable));
  private static readonly Lazy<(string Label, (string Name, string? Value)[] Vars)?> _mmxHeadless = new(() => FindHeadless(MmxExecutable));

  private static (string Label, (string Name, string? Value)[] Vars)? FindHeadless(string? executable) {
    // dosbox-staging on Windows quits before the autoexec under the dummy driver, so that host
    // takes itself out of the choice entirely and is left exactly as the caller set it up.
    if (executable == null || RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
      return ("the environment as given", []);
    foreach (var candidate in _candidates)
      if (StartsCleanly(executable, candidate.Vars))
        return candidate;
    if (Environment.GetEnvironmentVariable(_ALLOW_DISPLAY) == "1")
      return ("the desktop, by request", []);
    return null;
  }

  /// <summary>
  /// Whether the emulator gets past starting its video under <paramref name="vars"/>, probed with
  /// `-c exit`. Every caller passes an environment with DISPLAY removed, which is what makes the
  /// answer mean "headless" rather than merely "started".
  ///
  /// It is the ABORT that is being watched for, not the exit: an emulator that starts properly may
  /// well sit there afterwards - dosbox-staging holds the window open when a command finishes too
  /// quickly - so outliving the probe counts as success. Which makes the time bound part of the
  /// test rather than a safety net, and it has to bound the READ as well as the wait: reading both
  /// streams to the end first blocks until the emulator closes them, so a probe of an emulator
  /// that works never returns at all. That deadlock is invisible in a test run. It looks like a
  /// slow suite, right up until the run is killed with nothing to show.
  ///
  /// The MEMORY is bounded too: the streams are scanned for the refusal as they arrive and nothing
  /// is kept. The probe used to collect everything the emulator said into one string, and an
  /// emulator that keeps printing for the whole wait - one per candidate, four candidates - grew
  /// that string by gigabytes until the test host died with "Out of memory." (#897).
  /// </summary>
  internal static bool StartsCleanly(string executable, (string Name, string? Value)[] vars, int timeoutMs = 15000) {
    try {
      var probe = new ProcessStartInfo(executable, "-c exit") {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
      };
      Apply(vars, probe);

      using var process = Process.Start(probe)!;
      Task<bool>[] readers = [
        ScanForRefusal(process.StandardOutput.BaseStream),
        ScanForRefusal(process.StandardError.BaseStream),
      ];

      var exited = process.WaitForExit(timeoutMs);
      if (!exited) {
        process.Kill(entireProcessTree: true);
        process.WaitForExit(5000);
      }
      Task.WaitAll(readers, 5000);
      return !readers.Any(reader => reader.IsCompletedSuccessfully && reader.Result);
    } catch {
      return false;
    }
  }

  /// <summary>What an emulator prints when it cannot start its video.</summary>
  private static readonly string[] _refusals = ["ABORT", "Could not initialize video"];

  /// <summary>
  /// Reads <paramref name="stream"/> to its end and answers whether it contained a refusal. Keeps
  /// one chunk and a marker-length overlap, however much is read, and goes on draining after a
  /// match so the emulator never blocks on a full pipe.
  /// </summary>
  internal static Task<bool> ScanForRefusal(Stream stream) => Task.Run(() => {
    var overlap = _refusals.Max(marker => marker.Length) - 1;
    var buffer = new byte[4096];
    var carry = "";
    var found = false;
    int read;
    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
      if (found)
        continue;
      var window = carry + System.Text.Encoding.Latin1.GetString(buffer, 0, read);
      found = _refusals.Any(marker => window.Contains(marker, StringComparison.OrdinalIgnoreCase));
      carry = window[Math.Max(0, window.Length - overlap)..];
    }
    return found;
  });

  /// <summary>Sets or removes each named variable on <paramref name="psi"/> - a null value removes.</summary>
  private static void Apply((string Name, string? Value)[] vars, ProcessStartInfo psi) {
    foreach (var (name, value) in vars)
      if (value == null)
        psi.Environment.Remove(name);
      else
        psi.Environment[name] = value;
  }

  /// <summary>
  /// The wait a program gets. No longer stretched for a virtual X server, because there is no
  /// longer one to stretch for: an emulator that cannot run headless skips instead.
  /// </summary>
  private static int Deadline(int timeoutMs) => timeoutMs;

  /// <summary>
  /// A start-info for the emulator, started the way this host was found to accept.
  /// Every launch of DOSBox in the test suite must go through here - three fixtures used to build
  /// their own ProcessStartInfo and were the only ones still failing after this was introduced.
  /// </summary>
  public static ProcessStartInfo Launch(string arguments) {
    return Launch(Executable, _headless.Value, arguments, "DOSBOX_EXE");
  }

  private static ProcessStartInfo LaunchMmx(string arguments)
    => Launch(MmxExecutable, _mmxHeadless.Value, arguments, "DOSBOX_MMX_EXE");

  private static ProcessStartInfo Launch(
      string? executable,
      (string Label, (string Name, string? Value)[] Vars)? headless,
      string arguments,
      string executableVariable) {
    var testKind = executableVariable == "DOSBOX_MMX_EXE" ? "MMX execution tests" : "execution tests";
    Assume.That(executable, Is.Not.Null, $"{executableVariable} is not set - {testKind} skipped");
    Assume.That(headless, Is.Not.Null,
      $"{executable} has no way to run without a display on this host, so the execution tests skip "
      + $"rather than open a window each. Set {_ALLOW_DISPLAY}=1 to let it use the desktop, or point "
      + $"{executableVariable} at a build that runs headless.");

    var psi = new ProcessStartInfo(executable!, arguments) { UseShellExecute = false };
    Apply(headless!.Value.Vars, psi);
    return psi;
  }

  /// <summary>Runs <paramref name="exeBytes"/> in DOSBox; returns the redirected stdout text.</summary>
  public static string Run(byte[] exeBytes, int timeoutMs = 60000)
    => RunWithFiles(exeBytes, [], timeoutMs).Output;

  /// <summary>Runs an MMX-targeted executable under the configured Pentium-MMX DOSBox-X instance.</summary>
  public static string RunMmx(byte[] exeBytes, int timeoutMs = 60000)
    => RunWithFiles(exeBytes, [], timeoutMs, null, null, mmx: true).Output;

  /// <summary>
  /// R1/R2 screen-capture oracle: runs <paramref name="exeBytes"/> WITHOUT stdout redirection
  /// (so console output actually reaches the BIOS/video path), then runs the supplied capture
  /// program (a compiled BASIC helper that PEEKs B800 text memory into SCREEN.TXT) and returns
  /// that file's content - the observable screen, comparable across build variants.
  /// </summary>
  public static string RunWithScreenCapture(byte[] exeBytes, byte[] captureExe, int timeoutMs = 60000) {
    Assume.That(Executable, Is.Not.Null, "DOSBox not found - execution test skipped");
    var dir = Path.Combine(Path.GetTempPath(), "pbc-scr-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(dir);
    try {
      File.WriteAllBytes(Path.Combine(dir, "T.EXE"), exeBytes);
      File.WriteAllBytes(Path.Combine(dir, "CAP.EXE"), captureExe);
      var conf = Path.Combine(dir, "dosbox.conf");
      File.WriteAllText(conf, $"""
        [sdl]
        window_position = 9000,9000
        [dosbox]
        ems=true
        [autoexec]
        mount c "{dir}"
        c:
        cls
        T.EXE
        CAP.EXE
        echo ok > DONE.TXT
        exit
        """);
      var psi = Launch($"-conf \"{conf}\"");
      using var process = Process.Start(psi)!;
      var sentinel = Path.Combine(dir, "DONE.TXT");
      var deadline = Environment.TickCount64 + Deadline(timeoutMs);
      var minimized = false;
      while (!File.Exists(sentinel) && !process.HasExited && Environment.TickCount64 < deadline) {
        if (!minimized)
          minimized = TryHideWindow(process);
        Thread.Sleep(50);
      }
      var finished = File.Exists(sentinel);   // the sentinel alone, for the reason given below
      if (!process.HasExited) {
        if (finished)
          Thread.Sleep(200);
        process.Kill(entireProcessTree: true);
        process.WaitForExit(5000);
      }
      if (!finished)
        Assert.Fail("DOSBox screen-capture run timed out");
      var screen = Path.Combine(dir, "SCREEN.TXT");
      return File.Exists(screen) ? File.ReadAllText(screen) : "";
    } finally {
      try {
        Directory.Delete(dir, recursive: true);
      } catch (IOException) {
      }
    }
  }

  /// <summary>
  /// Runs a program without shell stdout redirection and returns files it creates. This is the
  /// graphics-console oracle: handle 1 remains CON, while the BASIC program can record POINT()
  /// samples through an explicit file handle for assertion after the emulator exits.
  /// </summary>
  public static Dictionary<string, string> RunUnredirectedWithFiles(
      byte[] exeBytes, IReadOnlyList<string> fetchFiles, int timeoutMs = 60000) {
    var dir = Path.Combine(Path.GetTempPath(), "pbc-con-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(dir);
    try {
      File.WriteAllBytes(Path.Combine(dir, "T.EXE"), exeBytes);
      var conf = Path.Combine(dir, "dosbox.conf");
      File.WriteAllText(conf, $"""
        [sdl]
        window_position = 9000,9000
        [dosbox]
        ems=true
        [autoexec]
        mount c "{dir}"
        c:
        T.EXE
        echo ok > DONE.TXT
        exit
        """);
      var psi = Launch($"-conf \"{conf}\"");
      using var process = Process.Start(psi)!;
      var sentinel = Path.Combine(dir, "DONE.TXT");
      var deadline = Environment.TickCount64 + Deadline(timeoutMs);
      var minimized = false;
      while (!File.Exists(sentinel) && !process.HasExited && Environment.TickCount64 < deadline) {
        if (!minimized)
          minimized = TryHideWindow(process);
        Thread.Sleep(50);
      }
      var completed = File.Exists(sentinel);
      if (!process.HasExited) {
        if (completed)
          Thread.Sleep(200);
        process.Kill(entireProcessTree: true);
        process.WaitForExit(5000);
      }
      if (!completed)
        Assert.Fail(process.HasExited
          ? "DOSBox exited before the unredirected program reached DONE.TXT"
          : "DOSBox unredirected run timed out");

      var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      foreach (var name in fetchFiles) {
        var path = Path.Combine(dir, name);
        if (File.Exists(path))
          files[name] = File.ReadAllText(path);
      }
      return files;
    } finally {
      try {
        Directory.Delete(dir, recursive: true);
      } catch (IOException) {
      }
    }
  }

  /// <summary>
  /// Runs multiple DOS executables in one DOSBox session without redirecting stdout and returns files
  /// left by the sequence. When chainFromFirst is set, only T0.EXE is launched from the DOS shell;
  /// the first image must CHAIN "T1.EXE" via DOS EXEC before returning to the shell. DOS shells
  /// may restore their own video mode between separately launched commands, destroying the framebuffer
  /// that the second image is supposed to inspect.
  /// </summary>
  public static Dictionary<string, string> RunUnredirectedSequenceWithFiles(
      IReadOnlyList<byte[]> executables, IReadOnlyList<string> fetchFiles,
      int timeoutMs = 60000, bool chainFromFirst = false) {
    ArgumentNullException.ThrowIfNull(executables);
    if (executables.Count == 0)
      throw new ArgumentException("At least one DOS executable is required.", nameof(executables));
    if (chainFromFirst && executables.Count < 2)
      throw new ArgumentException("CHAIN capture needs both the drawing program and its target.",
        nameof(executables));

    var dir = Path.Combine(Path.GetTempPath(), "pbc-seq-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(dir);
    try {
      for (var i = 0; i < executables.Count; ++i)
        File.WriteAllBytes(Path.Combine(dir, $"T{i}.EXE"), executables[i]);

      var commands = chainFromFirst ? "T0.EXE" : string.Join(Environment.NewLine,
        Enumerable.Range(0, executables.Count).Select(i => $"T{i}.EXE"));
      var conf = Path.Combine(dir, "dosbox.conf");
      File.WriteAllText(conf, $"""
        [sdl]
        window_position = 9000,9000
        [dosbox]
        ems=true
        [autoexec]
        mount c "{dir}"
        c:
        {commands}
        echo ok > DONE.TXT
        exit
        """);
      var psi = Launch($"-conf \"{conf}\"");
      using var process = Process.Start(psi)!;
      var sentinel = Path.Combine(dir, "DONE.TXT");
      var deadline = Environment.TickCount64 + Deadline(timeoutMs);
      var minimized = false;
      while (!File.Exists(sentinel) && !process.HasExited && Environment.TickCount64 < deadline) {
        if (!minimized)
          minimized = TryHideWindow(process);
        Thread.Sleep(50);
      }
      var completed = File.Exists(sentinel);
      if (!process.HasExited) {
        if (completed)
          Thread.Sleep(200);
        process.Kill(entireProcessTree: true);
        process.WaitForExit(5000);
      }
      if (!completed)
        Assert.Fail(process.HasExited
          ? "DOSBox exited before the executable sequence reached DONE.TXT"
          : "DOSBox executable sequence timed out");

      var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      foreach (var name in fetchFiles) {
        var path = Path.Combine(dir, name);
        if (File.Exists(path))
          files[name] = File.ReadAllText(path);
      }
      return files;
    } finally {
      try {
        Directory.Delete(dir, recursive: true);
      } catch (IOException) {
      }
    }
  }

  /// <summary>
  /// Runs <paramref name="exeBytes"/> in DOSBox and additionally retrieves the
  /// named files the program created in its working directory (e.g. UNITTEST.LOG).
  /// Optional <paramref name="stdinText"/> is redirected into the program;
  /// <paramref name="extraFiles"/> are placed beside it before the run.
  /// </summary>
  public static (string Output, Dictionary<string, string> Files) RunWithFiles(byte[] exeBytes, IReadOnlyList<string> fetchFiles, int timeoutMs = 60000, string? stdinText = null, IReadOnlyDictionary<string, string>? extraFiles = null) {
    return RunWithFiles(exeBytes, fetchFiles, timeoutMs, stdinText, extraFiles, mmx: false);
  }

  private static (string Output, Dictionary<string, string> Files) RunWithFiles(
      byte[] exeBytes,
      IReadOnlyList<string> fetchFiles,
      int timeoutMs,
      string? stdinText,
      IReadOnlyDictionary<string, string>? extraFiles,
      bool mmx) {

    var dir = Path.Combine(Path.GetTempPath(), "pbc-test-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(dir);
    try {
      // DONE.TXT is the completion sentinel: dosbox-staging blocks the autoexec
      // `exit` when the program finishes "too quickly" (its anti-vanish UX), so
      // the runner waits for the sentinel and then kills the emulator itself.
      File.WriteAllBytes(Path.Combine(dir, "T.EXE"), exeBytes);
      if (stdinText != null)
        File.WriteAllText(Path.Combine(dir, "IN.TXT"), stdinText);
      if (extraFiles != null)
        foreach (var (name, content) in extraFiles)
          File.WriteAllText(Path.Combine(dir, name), content);
      var run = stdinText != null ? "T.EXE < IN.TXT > T.OUT" : "T.EXE > T.OUT";
      var conf = Path.Combine(dir, "dosbox.conf");
      // window_position is best-effort (dosbox-staging 0.82.2 clamps off-screen
      // values, and rejects the old 'windowposition' spelling); the window is
      // actually hidden by minimizing it via the OS once it appears (below).
      File.WriteAllText(conf, $"""
        [sdl]
        window_position = 9000,9000
        {(mmx ? "[cpu]\ncputype=pentium_mmx\n" : "")}
        [dosbox]
        ems=true
        [autoexec]
        mount c "{dir}"
        c:
        {run}
        echo ok > DONE.TXT
        exit
        """);

      // No stream redirection: an undrained stdout pipe deadlocks DOSBox once it
      // fills. SDL_VIDEODRIVER=dummy is also avoided - dosbox-staging on Windows
      // quits before the autoexec runs with it; CI uses classic dosbox on Linux.
      // CreateNoWindow makes dosbox-staging hang before the autoexec; instead
      // the [sdl] windowposition above parks the window off-screen (dosbox-x)
      // so local runs do not disturb the desktop.
      var psi = mmx
        ? LaunchMmx($"-conf \"{conf}\"")
        : Launch($"-conf \"{conf}\"");

      using var process = Process.Start(psi)!;
      var sentinel = Path.Combine(dir, "DONE.TXT");
      var deadline = Environment.TickCount64 + Deadline(timeoutMs);
      var minimized = false;
      while (!File.Exists(sentinel) && !process.HasExited && Environment.TickCount64 < deadline) {
        if (!minimized)
          minimized = TryHideWindow(process);
        Thread.Sleep(50);
      }

      // The SENTINEL is the only evidence the program ran to the end. Counting a bare process exit
      // as "finished" too was a hole: an emulator that quit before its autoexec - which happens
      // under load, and happened once in a full 4300-test run - left an empty output file that the
      // caller then compared against the expected text and reported as a wrong ANSWER. A run that
      // did not complete is not an answer, so it says so instead.
      var completed = File.Exists(sentinel);
      if (!process.HasExited) {
        if (completed)
          Thread.Sleep(200); // let the redirection handles settle
        process.Kill(entireProcessTree: true);
        process.WaitForExit(5000);
      }
      if (!completed)
        Assert.Fail(process.HasExited
          ? "DOSBox exited without running the program to completion (no DONE.TXT) - the emulator "
            + "quit early rather than the program answering wrongly"
          : "DOSBox run timed out - generated program probably hangs");

      var outFile = Path.Combine(dir, "T.OUT");
      var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      foreach (var name in fetchFiles) {
        var path = Path.Combine(dir, name);
        if (File.Exists(path))
          files[name] = File.ReadAllText(path);
      }
      return (File.Exists(outFile) ? File.ReadAllText(outFile) : "", files);
    } finally {
      try {
        Directory.Delete(dir, recursive: true);
      } catch (IOException) {
        // best effort - DOSBox occasionally holds the dir a moment longer
      }
    }
  }

  /// <summary>
  /// dosbox-staging on Windows always shows its SDL window (off-screen positioning is
  /// clamped), so minimize it as soon as it appears - the tests read the redirected
  /// output file, never the screen. Returns true once handled (or on non-Windows,
  /// where CI runs headless under Xvfb and there is nothing to hide); false means the
  /// window has not been created yet, so the caller retries on the next poll.
  /// </summary>
  private static bool TryHideWindow(Process process) {
    if (!OperatingSystem.IsWindows())
      return true;
    process.Refresh();
    var handle = process.MainWindowHandle;
    if (handle == IntPtr.Zero)
      return false;
    ShowWindow(handle, SW_SHOWMINNOACTIVE);
    return true;
  }

  private const int SW_SHOWMINNOACTIVE = 7; // minimize without stealing focus

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

  /// <summary>Normalizes CRLF and trailing whitespace per line for golden comparison.</summary>
  public static string Normalize(string text) => string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd()));
}
