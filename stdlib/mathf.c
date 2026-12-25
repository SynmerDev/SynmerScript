#define _GNU_SOURCE
#include <math.h>
#include <stdint.h>

#define EXPORT(name) __attribute__((export_name(#name)))

// Return the tuple in field order without passing a writable script pointer.
EXPORT(sincosf)
uint64_t ss_sincosf(float x) {
    union { struct { float sin, cos; }; uint64_t bits; } pair;
    sincosf(x, &pair.sin, &pair.cos);
    return pair.bits;
}

EXPORT(log_base)
float ss_log_base(float x, float y) {
    if (isnan(x)) return x;
    if (isnan(y)) return y;
    if (y == 1 || (x != 1 && (y == 0 || y == INFINITY))) return NAN;
    return logf(x) / logf(y);
}

EXPORT(remainderf)
float ss_remainderf(float x, float y) {
    if (isnan(x)) return x;
    if (isnan(y)) return y;
    return remainderf(x, y);
}

// Match MathF's single-precision scaling, including the cutoff for large values.
EXPORT(round_digits_mode)
float ss_round(float x, unsigned digits, unsigned mode) {
    static const float powers[] = {1, 10, 100, 1000, 10000, 100000, 1000000};
    if (digits > 6 || mode > 4) __builtin_trap();
    if (!(fabsf(x) < 1e8f)) return x;
    float scale = powers[digits];
    float scaled = x * scale;
    switch (mode) {
        case 0: return nearbyintf(scaled) / scale;
        case 1: return roundf(scaled) / scale;
        case 2: return truncf(scaled) / scale;
        case 3: return floorf(scaled) / scale;
        default: return ceilf(scaled) / scale;
    }
}
