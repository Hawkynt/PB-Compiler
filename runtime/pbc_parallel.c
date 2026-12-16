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

/* O0315: three chunks in flight, one stage per chunk. A sections barrier
 * publishes the buffer before the next wave and prevents premature reuse. */
#define PBC_PIPELINE_CHUNK 64
#define PBC_PIPELINE_SLOTS 3

void rt_parallel_pipeline(int64_t first, int64_t step, int64_t trips, ...) {
  va_list args;
  int64_t (*produce)(int64_t);
  int64_t (*transform)(int64_t);
  void (*consume)(int64_t, int64_t);
  int64_t buffer[PBC_PIPELINE_SLOTS][PBC_PIPELINE_CHUNK];
  int64_t chunks;

  va_start(args, trips);
  produce = va_arg(args, int64_t (*)(int64_t));
  transform = va_arg(args, int64_t (*)(int64_t));
  consume = va_arg(args, void (*)(int64_t, int64_t));
  va_end(args);

  if (trips <= 0)
    return;
  chunks = (trips - 1) / PBC_PIPELINE_CHUNK + 1;

#ifdef _OPENMP
#pragma omp parallel
#endif
  {
    int64_t wave;
    for (wave = 0; wave < chunks + 2; ++wave) {
#ifdef _OPENMP
#pragma omp sections
#endif
      {
#ifdef _OPENMP
#pragma omp section
#endif
        {
          if (wave < chunks) {
            int64_t start = wave * PBC_PIPELINE_CHUNK;
            int64_t j;
            for (j = 0; j < PBC_PIPELINE_CHUNK && j < trips - start; ++j)
              buffer[wave % PBC_PIPELINE_SLOTS][j] = produce(first + (start + j) * step);
          }
        }
#ifdef _OPENMP
#pragma omp section
#endif
        {
          if (wave >= 1 && wave - 1 < chunks) {
            int64_t start = (wave - 1) * PBC_PIPELINE_CHUNK;
            int64_t j;
            int64_t *slot = buffer[(wave - 1) % PBC_PIPELINE_SLOTS];
            for (j = 0; j < PBC_PIPELINE_CHUNK && j < trips - start; ++j)
              slot[j] = transform(slot[j]);
          }
        }
#ifdef _OPENMP
#pragma omp section
#endif
        {
          if (wave >= 2 && wave - 2 < chunks) {
            int64_t start = (wave - 2) * PBC_PIPELINE_CHUNK;
            int64_t j;
            int64_t *slot = buffer[(wave - 2) % PBC_PIPELINE_SLOTS];
            for (j = 0; j < PBC_PIPELINE_CHUNK && j < trips - start; ++j)
              consume(first + (start + j) * step, slot[j]);
          }
        }
      }
    }
  }
}
