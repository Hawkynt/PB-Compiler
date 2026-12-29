using System.Diagnostics;
using PowerBasic.Compiler.Cli;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Runs one pb36 program through <c>--emit-c</c> and cc, or <c>--emit-llvm</c> and clang, linked against
/// <c>runtime/pbc_rt.c</c>, and answers what it printed. A missing compiler skips the test.
/// </summary>
public static class HostedTargets {

  public static readonly string[] Emitters = ["c", "llvm"];

  public static string Run(string emitter, string source, bool optimize) {
    var work = Directory.CreateTempSubdirectory("pbc-hosted-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      var emitted = Path.Combine(work.FullName, emitter == "c" ? "prog.c" : "prog.ll");
      var executable = Path.Combine(work.FullName, "prog.exe");
      File.WriteAllText(path, source);
      var log = new StringWriter();
      Assert.That(Driver.Run(["--dialect", "pb36", "--emit-" + emitter, optimize ? "--optimize" : "--no-optimize", "-O", emitted, path], log, log),
        Is.Zero, log.ToString());
      if (emitter == "llvm")   // pbc_rt.c has the process's main and calls the program's pb_main
        File.WriteAllText(emitted, File.ReadAllText(emitted).Replace("@main(", "@pb_main("));

      Assume.That(!OperatingSystem.IsWindows(), "pbc_rt.c needs unistd.h");
      var runtime = Path.Combine(RepositoryRoot(), "runtime");
      var build = Start(emitter == "c" ? "cc" : "clang",
        [.. emitter == "c" ? new[] { "-std=c99", "-O2" } : ["-O1"], "-w", "-I", runtime, "-o", executable, emitted, Path.Combine(runtime, "pbc_rt.c"), "-lm"]);
      Assume.That(build, Is.Not.Null, "no C compiler for this output on PATH");
      Assert.That(build!.Value.Code, Is.Zero, build.Value.Output);
      var run = Start(executable, [])!.Value;
      Assert.That(run.Code, Is.Zero, run.Output);
      return run.Output;
    } finally {
      work.Delete(recursive: true);
    }
  }

  private static (int Code, string Output)? Start(string file, string[] arguments) {
    var start = new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    try {
      using var process = Process.Start(start)!;
      var error = process.StandardError.ReadToEndAsync();
      var output = process.StandardOutput.ReadToEnd();
      process.WaitForExit();
      return (process.ExitCode, output + error.Result);
    } catch (System.ComponentModel.Win32Exception) {
      return null;
    }
  }

  internal static string RepositoryRoot() {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (!Directory.Exists(Path.Combine(directory!.FullName, "docs", "decompilation")))
      directory = directory.Parent;
    return directory.FullName;
  }
}
