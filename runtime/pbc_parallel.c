/* ==========================================================================
 * pbc_parallel.c - opt-in hosted parallel-loop runtime for O0311, O0312, O0315 and O0318.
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
#if defined(__linux__) && defined(_OPENMP) && _OPENMP >= 201307
#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif
#endif
#include <stdarg.h>
#include <stdint.h>
#include <string.h>

#ifdef _OPENMP
#include <omp.h>
#endif

#define PBC_PARALLEL_MIN_TRIPS 1024

#if defined(__linux__) && defined(_OPENMP) && _OPENMP >= 201307
#include <stdlib.h>
#include <unistd.h>
#include <sys/syscall.h>
#define PBC_NUMA_MAX_PAGES 65536
#define PBC_NUMA_QUERY_BATCH 128
#endif

typedef void (*pbc_parallel_body)(int64_t);

static void pbc_parallel_run(int64_t first, int64_t step, int64_t trips, pbc_parallel_body body) {
#ifdef _OPENMP
#pragma omp parallel for schedule(static)
#endif
  for (int64_t ordinal = 0; ordinal < trips; ++ordinal)
    body(first + ordinal * step);
}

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
  pbc_parallel_body body;

  va_start(args, trips);
  body = va_arg(args, pbc_parallel_body);
  va_end(args);

  pbc_parallel_run(first, step, trips, body);
}

#if defined(__linux__) && defined(_OPENMP) && _OPENMP >= 201307
/* One balanced contiguous slice per worker unless a resident page has a local worker.
 * Start the local search at the balanced owner, so equally local workers share work. */
static int pbc_numa_owner(int page, int pages, int node, const int *nodes, int workers) {
  int preferred = (int)((int64_t)page * workers / pages);
  if (node < 0)
    return preferred;
  for (int i = 0; i < workers; ++i) {
    int worker = (int)(((int64_t)preferred + i) % workers);
    if (nodes[worker] == node)
      return worker;
  }
  return preferred;
}

static int64_t pbc_numa_start(int page, int64_t firstCount, int64_t perPage) {
  return page == 0 ? 0 : firstCount + (page - 1) * perPage;
}

/* Query only: no memory is touched, migrated or initialized here. */
static void pbc_numa_query(uintptr_t base, int64_t width, long pageSize, int pages,
    int64_t firstCount, int64_t perPage, int *owners) {
  for (int i = 0; i < pages; ++i)
    owners[i] = -1;
#if defined(SYS_move_pages)
  for (int i = 0; i < pages; i += PBC_NUMA_QUERY_BATCH) {
    void *addresses[PBC_NUMA_QUERY_BATCH];
    int count = pages - i < PBC_NUMA_QUERY_BATCH ? pages - i : PBC_NUMA_QUERY_BATCH;
    for (int j = 0; j < count; ++j) {
      uintptr_t address = base + (uintptr_t)pbc_numa_start(i + j, firstCount, perPage) * (uintptr_t)width;
      addresses[j] = (void *)(address - address % (uintptr_t)pageSize);
    }
    if (syscall(SYS_move_pages, 0, (unsigned long)count, addresses, NULL, owners + i, 0) < 0) {
      for (int j = 0; j < count; ++j)
        owners[i + j] = -1;
      break;
    }
  }
#else
  (void)base; (void)width; (void)pageSize; (void)firstCount; (void)perPage;
#endif
}

static int pbc_numa_node(void) {
#if defined(SYS_getcpu)
  unsigned int node;
  if (syscall(SYS_getcpu, NULL, &node, NULL) == 0 && node <= INT32_MAX)
    return (int)node;
#endif
  return -1;
}

static int pbc_numa_run(int64_t first, int64_t step, int64_t trips, void *array,
    int64_t width, pbc_parallel_body body) {
  if (!array || trips <= 0 || trips > INT32_MAX || width <= 0
      || omp_get_proc_bind() == omp_proc_bind_false || omp_get_num_places() <= 1)
    return 0;
  uintptr_t base = (uintptr_t)array;
  long pageSize = sysconf(_SC_PAGESIZE);
  if (pageSize <= 0 || pageSize % width != 0 || base % (uint64_t)width != 0
      || (uint64_t)trips > (UINTPTR_MAX - base) / (uint64_t)width)
    return 0;

  int64_t perPage = pageSize / width;
  int64_t firstCount = (pageSize - (long)(base % (uintptr_t)pageSize)) / width;
  if (trips <= firstCount)
    return 0;
  int64_t pages = 2 + (trips - firstCount - 1) / perPage;
  int capacity = omp_get_max_threads();
  if (pages > PBC_NUMA_MAX_PAGES || capacity <= 1 || (size_t)capacity > SIZE_MAX / sizeof(int))
    return 0;

  int *owners = malloc((size_t)pages * sizeof(int));
  int *nodes = malloc((size_t)capacity * sizeof(int));
  if (!owners || !nodes) {
    free(owners);
    free(nodes);
    return 0;
  }
  pbc_numa_query(base, width, pageSize, (int)pages, firstCount, perPage, owners);

#pragma omp parallel proc_bind(spread)
  {
    int worker = omp_get_thread_num();
    int workers = omp_get_num_threads();
    nodes[worker] = pbc_numa_node();
#pragma omp barrier
#pragma omp single
    {
      for (int page = 0; page < pages; ++page)
        owners[page] = pbc_numa_owner(page, (int)pages, owners[page], nodes, workers);
    }

    for (int page = 0; page < pages; ++page) {
      if (owners[page] != worker)
        continue;
      int64_t begin = pbc_numa_start(page, firstCount, perPage);
      int64_t end = pbc_numa_start(page + 1, firstCount, perPage);
      if (end > trips)
        end = trips;
      for (int64_t ordinal = begin; ordinal < end; ++ordinal)
        body(first + ordinal * step);
    }
  }
  free(nodes);
  free(owners);
  return 1;
}
#endif

void rt_parallel_for_numa(int64_t first, int64_t step, int64_t trips, void *array, int64_t width, ...) {
  va_list args;
  va_start(args, width);
  pbc_parallel_body body = va_arg(args, pbc_parallel_body);
  va_end(args);

#if defined(__linux__) && defined(_OPENMP) && _OPENMP >= 201307
  if (pbc_numa_run(first, step, trips, array, width, body))
    return;
#else
  (void)array;
  (void)width;
#endif
  pbc_parallel_run(first, step, trips, body);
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
