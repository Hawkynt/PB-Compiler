/* Hosted O0319 integer chain kernel. No OpenMP build: the original IR loop runs. */
#include <stdint.h>

#if defined(_OPENMP) && _OPENMP >= 201511
#include <omp.h>
#endif

int32_t rt_gpu_try_chain(void *first, void *second, void *output, int64_t trips, int64_t program) {
#if defined(_OPENMP) && _OPENMP >= 201511
  if (trips < 65536 || trips > INT32_MAX || program <= 0 || ((uint64_t)program >> 45) != 0)
    return 0;
  for (uint64_t code = (uint64_t)program; code != 0; code >>= 3)
    if ((code & 7) == 0 || (code & 7) == 7)
      return 0;

  int device = omp_get_default_device();
  if (device < 0 || device >= omp_get_num_devices())
    return 0;

  const uint32_t *a = (const uint32_t *)first;
  const uint32_t *b = (const uint32_t *)second;
  uint32_t *dest = (uint32_t *)output;
  uint64_t encoded = (uint64_t)program;
#pragma omp target teams distribute parallel for device(device) \
    map(to: a[0:trips], b[0:trips]) map(from: dest[0:trips]) firstprivate(encoded)
  for (int64_t i = 0; i < trips; ++i) {
    uint32_t value = a[i], rhs = b[i];
    for (uint64_t code = encoded; code != 0; code >>= 3)
      switch (code & 7) {
        case 1: value = (uint32_t)((uint64_t)value + rhs); break;
        case 2: value = (uint32_t)((uint64_t)value - rhs); break;
        case 3: value = (uint32_t)((uint64_t)value * rhs); break;
        case 4: value &= rhs; break;
        case 5: value |= rhs; break;
        case 6: value ^= rhs; break;
      }
    dest[i] = value;
  }
  return 1;
#else
  (void)first;
  (void)second;
  (void)output;
  (void)trips;
  (void)program;
  return 0;
#endif
}
