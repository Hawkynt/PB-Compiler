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
#include <string.h>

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

/* O0313: native-endian typed storage, unsigned modular arithmetic. */
static uint64_t scan_load(const unsigned char *p, int32_t width) {
  switch (width) {
    case 1: { uint8_t v; memcpy(&v, p, 1); return v; }
    case 2: { uint16_t v; memcpy(&v, p, 2); return v; }
    case 4: { uint32_t v; memcpy(&v, p, 4); return v; }
    default: { uint64_t v; memcpy(&v, p, 8); return v; }
  }
}

static void scan_store(unsigned char *p, int32_t width, uint64_t value) {
  switch (width) {
    case 1: { uint8_t v = (uint8_t)value; memcpy(p, &v, 1); break; }
    case 2: { uint16_t v = (uint16_t)value; memcpy(p, &v, 2); break; }
    case 4: { uint32_t v = (uint32_t)value; memcpy(p, &v, 4); break; }
    default: memcpy(p, &value, 8); break;
  }
}

/* ABI operator numbers: add, multiply, and, or, xor. */
static uint64_t scan_combine(int32_t op, uint64_t a, uint64_t b) {
  switch (op) {
    case 0: return a + b;
    case 1: return a * b;
    case 2: return a & b;
    case 3: return a | b;
    default: return a ^ b;
  }
}

#define PBC_SCAN_MAX_CHUNKS 64

static int64_t scan_boundary(int64_t trips, int chunks, int chunk) {
  return trips / chunks * chunk + (trips % chunks < chunk ? trips % chunks : chunk);
}

/* The compiler proves disjoint, contiguous, in-bounds slices, including dst[-1]. */
void rt_parallel_scan(void *input, void *output, int64_t trips, int32_t width, int32_t op) {
  const unsigned char *src = input;
  unsigned char *dst = output;
  uint64_t offsets[PBC_SCAN_MAX_CHUNKS];
  uint64_t seed, identity;
  int chunks = 1, chunk;

  if (trips <= 0 || (width != 1 && width != 2 && width != 4 && width != 8)
      || op < 0 || op > 4)
    return;
#ifdef _OPENMP
  chunks = omp_get_max_threads();
  if (chunks > PBC_SCAN_MAX_CHUNKS)
    chunks = PBC_SCAN_MAX_CHUNKS;
#endif
  if (chunks > trips)
    chunks = (int)trips;
  seed = scan_load(dst - width, width);
  identity = op == 1 ? UINT64_C(1) : op == 2 ? UINT64_MAX : UINT64_C(0);

#ifdef _OPENMP
#pragma omp parallel for schedule(static)
#endif
  for (chunk = 0; chunk < chunks; ++chunk) {
    int64_t i, end = scan_boundary(trips, chunks, chunk + 1);
    uint64_t partial = identity;
    for (i = scan_boundary(trips, chunks, chunk); i < end; ++i)
      partial = scan_combine(op, partial, scan_load(src + i * width, width));
    offsets[chunk] = partial;
  }

  for (chunk = 0; chunk < chunks; ++chunk) {
    uint64_t partial = offsets[chunk];
    offsets[chunk] = seed;
    seed = scan_combine(op, seed, partial);
  }

#ifdef _OPENMP
#pragma omp parallel for schedule(static)
#endif
  for (chunk = 0; chunk < chunks; ++chunk) {
    int64_t i, end = scan_boundary(trips, chunks, chunk + 1);
    uint64_t prefix = offsets[chunk];
    for (i = scan_boundary(trips, chunks, chunk); i < end; ++i) {
      prefix = scan_combine(op, prefix, scan_load(src + i * width, width));
      scan_store(dst + i * width, width, prefix);
    }
  }
}
