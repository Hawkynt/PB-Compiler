using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace PowerBasic.Compiler;

/// <summary>
/// Lets a recursive pass follow source nesting of any depth. A recursive entry point asks
/// <see cref="IsShort"/> first; when the current thread's stack runs low it continues the very same
/// call through <see cref="RunOnFreshStack{T}"/>, which runs it on a new thread with an empty stack,
/// waits for it, and hands back its result or rethrows its exception unchanged. Ordinary programs never
/// run short, so they pay one cheap stack probe per call and never a thread.
/// </summary>
/// <remarks>
/// The calling thread blocks while the fresh one works, so the work stays strictly sequential: no pass
/// sees two threads at once. Thread-local state does not travel; the compiler keeps none on a path a
/// guard can hop across (the <c>[ThreadStatic]</c> flag in alias analysis sits below every guard).
/// </remarks>
internal static class StackGuard {

  /// <summary>
  /// The stack of each fresh thread: address space reserved, committed only as deep as the work goes.
  /// Big enough that even 100 000 nested levels hop only a few dozen times.
  /// </summary>
  internal const int FreshStackBytes = 16 * 1024 * 1024;

  /// <summary>
  /// How often this thread has moved work to a fresh stack. Lets a test tell a pass that follows deep
  /// nesting without recursing apart from one that only survives it by hopping.
  /// </summary>
  [ThreadStatic] private static int _hopsFromThisThread;

  internal static int HopsFromThisThread => _hopsFromThisThread;

  /// <summary>True when the current thread lacks the stack to recurse safely any deeper.</summary>
  public static bool IsShort => !RuntimeHelpers.TryEnsureSufficientExecutionStack();

  /// <summary>Runs <paramref name="work"/> on a fresh thread and returns its result.</summary>
  public static T RunOnFreshStack<T>(Func<T> work) {
    var result = default(T)!;
    RunOnFreshStack(() => { result = work(); });   // a statement lambda: the Action overload, not this one
    return result;
  }

  /// <summary>Runs <paramref name="work"/> on a fresh thread and waits for it.</summary>
  public static void RunOnFreshStack(Action work) {
    ++_hopsFromThisThread;
    ExceptionDispatchInfo? failure = null;
    var culture = CultureInfo.CurrentCulture;
    var uiCulture = CultureInfo.CurrentUICulture;
    var thread = new Thread(() => {
      CultureInfo.CurrentCulture = culture;
      CultureInfo.CurrentUICulture = uiCulture;
      try {
        work();
      } catch (Exception error) {
        failure = ExceptionDispatchInfo.Capture(error);
      }
    }, FreshStackBytes) { Name = "pbc (deep nesting)" };
    thread.Start();
    thread.Join();
    failure?.Throw();
  }
}
