/* ==========================================================================
 * pbc_parallel.c - opt-in hosted parallel-loop runtime for O0311/O0312.
 *
 * Build this file with OpenMP enabled and link it beside pbc_rt.c when code was
 * emitted with --parallel-loops, for example:
 *
 *   cc -std=c99 -O2 -fopenmp -I runtime -o prog prog.c \
 *      runtime/pbc_rt.c runtime/pbc_parallel.c -lm
 *
 * Without OpenMP the file still builds, but rt_parallel_should_run() always
 * selects the compiler-retained sequential version of the loop.
 * ========================================================================== */
#include <stdarg.h>
#include <stdint.h>

#ifdef _OPENMP
#include <omp.h>
#endif

#define PBC_PARALLEL_MIN_TRIPS 1024

int32_t rt_parallel_should_run(int64_t trips) {
#ifdef _OPENMP
  return trips >= PBC_PARALLEL_MIN_TRIPS && omp_get_max_threads() > 1;
#else
  (void)trips;
  return 0;
#endif
}

void rt_parallel_for(int64_t first, int64_t step, int64_t trips, ...) {
  va_list args;
  void (*body)(int64_t);
  int64_t ordinal;

  va_start(args, trips);
  body = va_arg(args, void (*)(int64_t));
  va_end(args);

#ifdef _OPENMP
#pragma omp parallel for schedule(static)
#endif
  for (ordinal = 0; ordinal < trips; ++ordinal)
    body(first + ordinal * step);
}

/* The callback returns an input bit pattern, not a running total. OpenMP
 * initializes each private reduction copy to the operator's identity and
 * combines them with the original initial value only after the workers finish.
 * Unsigned arithmetic makes wraparound defined even for 64-bit products.
 * Without OpenMP the same entry points provide an ordinary sequential fold. */
#define PBC_PRAGMA_IMPL(x) _Pragma(#x)
#define PBC_PRAGMA(x) PBC_PRAGMA_IMPL(x)
#ifdef _OPENMP
#define PBC_REDUCTION(op) PBC_PRAGMA(omp parallel for schedule(static) reduction(op:result))
#else
#define PBC_REDUCTION(op)
#endif

#define PBC_DEFINE_REDUCTION(name, op) \
  uint64_t rt_parallel_reduce_##name(int64_t first, int64_t step, int64_t trips, uint64_t initial, ...) { \
    va_list args; \
    uint64_t (*body)(int64_t); \
    uint64_t result = initial; \
    int64_t ordinal; \
    va_start(args, initial); \
    body = va_arg(args, uint64_t (*)(int64_t)); \
    va_end(args); \
    PBC_REDUCTION(op) \
    for (ordinal = 0; ordinal < trips; ++ordinal) \
      result op##= body(first + ordinal * step); \
    return result; \
  }

PBC_DEFINE_REDUCTION(add, +)
PBC_DEFINE_REDUCTION(mul, *)
PBC_DEFINE_REDUCTION(and, &)
PBC_DEFINE_REDUCTION(or, |)
PBC_DEFINE_REDUCTION(xor, ^)

#undef PBC_DEFINE_REDUCTION
#undef PBC_REDUCTION
#undef PBC_PRAGMA
#undef PBC_PRAGMA_IMPL
