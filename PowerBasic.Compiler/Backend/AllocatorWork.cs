namespace PowerBasic.Compiler.Backend;

/// <summary>
/// How much of a function the register allocator walked whole (#997): every liveness analysis computed
/// afresh and every value census adds the instructions it visited. The count belongs to the thread that
/// allocates, as the liveness answer it caches does, so a test reads the work of its own build.
/// </summary>
internal static class AllocatorWork {

  [ThreadStatic]
  private static long _instructionsWalked;

  /// <summary>The instructions the walks of this thread have visited so far.</summary>
  public static long InstructionsWalked => _instructionsWalked;

  /// <summary>Counts one walk of <paramref name="instructions"/> instructions.</summary>
  public static void Walked(int instructions) => _instructionsWalked += instructions;

}
