#include <stdint.h>

#define EXPORT(name) __attribute__((export_name(#name)))
#define PAGE_SIZE 65536ull
#define MARK 1u

extern uint8_t __heap_base;

typedef struct {
    uint32_t count;
    const uint32_t *offsets;
} RootMap;

typedef struct {
    uint32_t id;
    uint32_t offset;
} InterfaceOffset;

typedef struct {
    uint32_t size;
    RootMap refs;
    uint32_t base_type;
    uint32_t vtable_base;
    uint32_t is_interface;
    uint32_t interface_count;
    const InterfaceOffset *interfaces;
} Type;

typedef struct StaticRoots {
    struct StaticRoots *next;
    uint32_t base;
    RootMap refs;
} StaticRoots;

typedef struct Frame {
    struct Frame *previous;
    uint32_t size;
    RootMap refs;
} Frame;

typedef struct {
    uint32_t ref;
    uint32_t generation;
    uint32_t next_free;
} HostRoot;

typedef struct {
    uint32_t type_id;
    uint32_t size_and_mark;
} Block;

_Static_assert(sizeof(Block) == 8 && sizeof(Frame) == 16, "wasm32 ABI");

static struct {
    enum { EMPTY, LOADING, RUNNING } phase;
    uint32_t max_pages;
    uint32_t type_count, registered;
    Type *types;
    StaticRoots *statics;
    HostRoot *hosts;
    uint32_t host_capacity, first_free_host;
    Block **work;
    uint32_t work_capacity;
    uint32_t stack_base, stack_limit;
    Frame *top;
    uint32_t heap_base, end;
    Block *free;
} rt;

static void require(int condition) {
    if (!condition)
        __builtin_trap();
}

static uint32_t aligned(uint64_t size) {
    require(size <= UINT32_MAX - 7u);
    return (uint32_t)(size + 7) & ~7u;
}

static uint64_t memory_size(void) {
    return __builtin_wasm_memory_size(0) * PAGE_SIZE;
}

static void *reserve(uint64_t bytes) {
    uint32_t start = rt.end;
    uint32_t end = aligned(start + bytes);
    require(end <= memory_size());
    rt.end = end;
    return __builtin_memset((void *)start, 0, end - start);
}

EXPORT(ss_init)
void ss_init(uint32_t type_count, uint32_t host_capacity, uint32_t work_capacity,
             uint32_t stack_bytes, uint32_t max_pages) {
    require(rt.phase == EMPTY && max_pages <= 65536 && __builtin_wasm_memory_size(0) <= max_pages);
    rt.phase = LOADING;
    rt.max_pages = max_pages;
    rt.end = aligned((uint32_t)&__heap_base);
    rt.type_count = type_count;
    rt.types = reserve((uint64_t)type_count * sizeof(Type));
    rt.host_capacity = host_capacity;
    rt.hosts = reserve((uint64_t)host_capacity * sizeof(HostRoot));
    for (uint32_t i = 0; i < host_capacity; ++i)
        rt.hosts[i].next_free = i + 1;
    rt.work_capacity = work_capacity;
    rt.work = reserve((uint64_t)work_capacity * sizeof(Block *));
    rt.stack_base = (uint32_t)reserve(stack_bytes);
    rt.stack_limit = rt.end;
}

EXPORT(ss_reserve)
uint32_t ss_reserve(uint32_t bytes) {
    require(rt.phase == LOADING);
    return (uint32_t)reserve(bytes);
}

static RootMap root_map(uint32_t size, uint32_t count, uint32_t offsets, uint32_t limit) {
    if (count)
        require(offsets >= rt.stack_limit && offsets % 4 == 0 &&
                offsets + (uint64_t)count * 4 <= limit);
    RootMap map = {count, (const uint32_t *)offsets};
    for (uint32_t i = 0; i < count; ++i) {
        uint32_t offset = map.offsets[i];
        require(offset % 4 == 0 && offset + 4ull <= size);
    }
    return map;
}

static Type *type_at(uint32_t id) {
    require(id && id <= rt.type_count);
    return &rt.types[id - 1];
}

static Type *register_type(uint32_t id) {
    require(rt.phase == LOADING);
    Type *type = type_at(id);
    require(!type->size && !type->is_interface);
    ++rt.registered;
    return type;
}

EXPORT(ss_interface_type)
void ss_interface_type(uint32_t id) {
    register_type(id)->is_interface = 1;
}

EXPORT(ss_type)
void ss_type(uint32_t id, uint32_t size, uint32_t count, uint32_t offsets,
             uint32_t base_type, uint32_t vtable_base) {
    require(size);
    Type *type = register_type(id);
    if (base_type)
        require(base_type < id && type_at(base_type)->size && type_at(base_type)->size <= size);
    type->size = size;
    type->refs = root_map(size, count, offsets, rt.end);
    type->base_type = base_type;
    type->vtable_base = vtable_base;
}

// During loading the host fills the returned pairs in increasing global interface ID order.
EXPORT(ss_interfaces)
uint32_t ss_interfaces(uint32_t id, uint32_t count) {
    Type *type = type_at(id);
    require(rt.phase == LOADING && type->size && !type->interfaces && count);
    type->interface_count = count;
    type->interfaces = reserve((uint64_t)count * sizeof(InterfaceOffset));
    return (uint32_t)type->interfaces;
}

static const InterfaceOffset *find_interface(const Type *type, uint32_t target) {
    uint32_t lo = 0, hi = type->interface_count;
    while (lo < hi) {
        uint32_t mid = lo + (hi - lo) / 2;
        const InterfaceOffset *entry = &type->interfaces[mid];
        if (entry->id == target)
            return entry;
        if (entry->id < target)
            lo = mid + 1;
        else
            hi = mid;
    }
    return 0;
}

EXPORT(ss_is)
uint32_t ss_is(uint32_t ref, uint32_t target) {
    if (!ref)
        return 0;
    uint32_t id = ((Block *)ref)[-1].type_id;
    if (type_at(target)->is_interface)
        return find_interface(type_at(id), target) != 0;
    while (id && id != target)
        id = type_at(id)->base_type;
    return id != 0;
}

EXPORT(ss_vtable)
uint32_t ss_vtable(uint32_t ref) {
    require(ref);
    return type_at(((Block *)ref)[-1].type_id)->vtable_base;
}

EXPORT(ss_interface)
uint32_t ss_interface(uint32_t ref, uint32_t target) {
    require(ref);
    Type *type = type_at(((Block *)ref)[-1].type_id);
    const InterfaceOffset *entry = find_interface(type, target);
    require(entry != 0);
    return type->vtable_base + entry->offset;
}

EXPORT(ss_static_roots)
void ss_static_roots(uint32_t base, uint32_t count, uint32_t offsets) {
    require(rt.phase == LOADING && base >= rt.stack_limit && base % 4 == 0 && base <= rt.end);
    RootMap refs = root_map(rt.end - base, count, offsets, rt.end);
    StaticRoots *group = reserve(sizeof(StaticRoots));
    *group = (StaticRoots){rt.statics, base, refs};
    rt.statics = group;
}

EXPORT(ss_start)
void ss_start(void) {
    require(rt.phase == LOADING && rt.registered == rt.type_count);
    rt.heap_base = rt.end;
    rt.phase = RUNNING;
}

static void *push_frame(uint32_t bytes, RootMap refs) {
    require(rt.phase == RUNNING);
    uint32_t start = rt.top ? (uint32_t)(rt.top + 1) + rt.top->size : rt.stack_base;
    uint32_t end = aligned((uint64_t)start + sizeof(Frame) + bytes);
    require(end <= rt.stack_limit);
    Frame *frame = (Frame *)start;
    *frame = (Frame){rt.top, end - start - sizeof(Frame), refs};
    __builtin_memset(frame + 1, 0, frame->size);
    rt.top = frame;
    return frame + 1;
}

EXPORT(ss_push)
uint32_t ss_push(uint32_t bytes, uint32_t count, uint32_t offsets) {
    return (uint32_t)push_frame(bytes, root_map(bytes, count, offsets, rt.heap_base));
}

EXPORT(ss_pop)
void ss_pop(uint32_t data) {
    require(rt.top && (uint32_t)(rt.top + 1) == data);
    rt.top = rt.top->previous;
}

// Odd generations denote occupied slots. Never recycle a generation after wrap.
static HostRoot *host_slot(uint64_t handle) {
    uint32_t index = (uint32_t)handle;
    uint32_t generation = (uint32_t)(handle >> 32);
    require(index < rt.host_capacity && (generation & 1));
    HostRoot *slot = &rt.hosts[index];
    require(slot->generation == generation);
    return slot;
}

EXPORT(ss_root_new)
uint64_t ss_root_new(void) {
    uint32_t index = rt.first_free_host;
    require(rt.phase == RUNNING && index < rt.host_capacity);
    HostRoot *slot = &rt.hosts[index];
    rt.first_free_host = slot->next_free;
    return (uint64_t)++slot->generation << 32 | index;
}

EXPORT(ss_root_get)
uint32_t ss_root_get(uint64_t handle) {
    return host_slot(handle)->ref;
}

EXPORT(ss_root_set)
void ss_root_set(uint64_t handle, uint32_t ref) {
    host_slot(handle)->ref = ref;
}

EXPORT(ss_root_release)
void ss_root_release(uint64_t handle) {
    HostRoot *slot = host_slot(handle);
    slot->ref = 0;
    if (++slot->generation) {
        slot->next_free = rt.first_free_host;
        rt.first_free_host = (uint32_t)handle;
    }
}

static void mark(uint32_t ref, uint32_t *depth) {
    if (!ref)
        return;
    require(ref % 8 == 0 && ref > rt.heap_base && ref < rt.end);
    Block *block = (Block *)(ref - sizeof(Block));
    if (block->size_and_mark & MARK)
        return;
    require(*depth < rt.work_capacity);
    block->size_and_mark |= MARK;
    rt.work[(*depth)++] = block;
}

static void trace(uint32_t base, RootMap map, uint32_t *depth) {
    for (uint32_t i = 0; i < map.count; ++i)
        mark(*(uint32_t *)(base + map.offsets[i]), depth);
}

// The free list link occupies the first word of a dead object's payload.
static Block **next_free(Block *block) {
    return (Block **)(block + 1);
}

static void sweep(void) {
    Block **tail = &rt.free;
    Block *run = 0;
    for (uint32_t cursor = rt.heap_base; cursor < rt.end;) {
        Block *block = (Block *)cursor;
        uint32_t size = block->size_and_mark & ~MARK;
        if (block->size_and_mark & MARK) {
            block->size_and_mark = size;
            if (run) {
                *tail = run;
                tail = next_free(run);
                run = 0;
            }
        } else if (run) {
            run->size_and_mark += size;
        } else {
            block->type_id = 0;
            run = block;
        }
        cursor += size;
    }
    if (run)
        rt.end = (uint32_t)run;
    *tail = 0;
}

EXPORT(ss_collect)
void ss_collect(void) {
    require(rt.phase == RUNNING);
    uint32_t depth = 0;
    for (StaticRoots *group = rt.statics; group; group = group->next)
        trace(group->base, group->refs, &depth);
    for (Frame *frame = rt.top; frame; frame = frame->previous)
        trace((uint32_t)(frame + 1), frame->refs, &depth);
    for (uint32_t i = 0; i < rt.host_capacity; ++i)
        mark(rt.hosts[i].ref, &depth);
    while (depth) {
        Block *block = rt.work[--depth];
        trace((uint32_t)(block + 1), type_at(block->type_id)->refs, &depth);
    }
    sweep();
}

static Block *append_block(uint32_t bytes) {
    Block *block = (Block *)rt.end;
    rt.end += bytes;
    block->size_and_mark = bytes;
    return block;
}

static Block *try_allocate(uint32_t bytes) {
    for (Block **link = &rt.free; *link; link = next_free(*link)) {
        Block *block = *link;
        uint32_t size = block->size_and_mark;
        if (size < bytes)
            continue;
        Block *next = *next_free(block);
        if (size - bytes >= 16) {
            Block *rest = (Block *)((uint32_t)block + bytes);
            *rest = (Block){0, size - bytes};
            *next_free(rest) = next;
            block->size_and_mark = bytes;
            next = rest;
        }
        *link = next;
        return block;
    }
    if (bytes > UINT32_MAX - rt.end || (uint64_t)rt.end + bytes > memory_size())
        return 0;
    return append_block(bytes);
}

EXPORT(ss_alloc)
uint32_t ss_alloc(uint32_t id) {
    require(rt.phase == RUNNING);
    Type *type = type_at(id);
    require(type->size);
    uint32_t bytes = aligned(sizeof(Block) + (uint64_t)type->size);
    Block *block = try_allocate(bytes);
    if (!block) {
        ss_collect();
        block = try_allocate(bytes);
    }
    if (!block) {
        uint32_t end = aligned((uint64_t)rt.end + bytes);
        uint32_t pages = (uint32_t)((end + PAGE_SIZE - 1) / PAGE_SIZE);
        require(pages <= rt.max_pages);
        uint32_t extra = pages - __builtin_wasm_memory_size(0);
        require(__builtin_wasm_memory_grow(0, extra) != UINT32_MAX);
        block = append_block(bytes);
    }
    block->type_id = id;
    __builtin_memset(block + 1, 0, type->size);
    return (uint32_t)(block + 1);
}

typedef struct Delegate {
    uint32_t target;
    uint32_t function;
    struct Delegate *next;
} Delegate;

static uint32_t delegate_type(const Delegate *node) {
    return ((const Block *)node)[-1].type_id;
}

static int same_handler(const Delegate *a, const Delegate *b) {
    return a->target == b->target && a->function == b->function;
}

EXPORT(ss_delegate_equal)
int ss_delegate_equal(const Delegate *a, const Delegate *b) {
    while (a != b) {
        if (!a || !b || !same_handler(a, b))
            return 0;
        a = a->next;
        b = b->next;
    }
    return 1;
}

// Both input lists are rooted by the caller. Protect the new prefix across
// allocations and share the immutable suffix with any in-flight invocation.
static Delegate *copy_prefix(Delegate *first, Delegate *end, Delegate *suffix) {
    if (first == end)
        return suffix;
    uint32_t type = delegate_type(first);
    const uint32_t offset = 0;
    Delegate **head = push_frame(sizeof(Delegate *), (RootMap){1, &offset});
    Delegate **tail = head;
    for (Delegate *node = first; node != end; node = node->next) {
        Delegate *copy = (Delegate *)ss_alloc(type);
        copy->target = node->target;
        copy->function = node->function;
        *tail = copy;
        tail = &copy->next;
    }
    *tail = suffix;
    Delegate *result = *head;
    ss_pop((uint32_t)head);
    return result;
}

EXPORT(ss_delegate_combine)
Delegate *ss_delegate_combine(Delegate *a, Delegate *b) {
    if (!a || !b)
        return a ? a : b;
    require(delegate_type(a) == delegate_type(b));
    return copy_prefix(a, 0, b);
}

typedef struct {
    Delegate *right;
    uint32_t left_size, period;
} Factor;

// Two-Way string matching needs the maximal suffix in both orders. Only
// equality matters to delegates, so any total order on handler pairs works.
static Factor maximal_suffix(Delegate *pattern, int reverse) {
    Factor best = {pattern, 0, 1};
    Delegate *candidate = pattern->next;
    Delegate *x = pattern, *y = candidate;
    uint32_t start = 1, matched = 0;
    while (y) {
        if (same_handler(x, y)) {
            y = y->next;
            if (++matched < best.period) {
                x = x->next;
                continue;
            }
            start += matched;
            candidate = y;
        } else {
            int less = x->target != y->target ? x->target < y->target : x->function < y->function;
            if (less != reverse) {
                best = (Factor){candidate, start, 1};
                candidate = candidate->next;
                ++start;
            } else {
                start += matched + 1;
                candidate = y->next;
                best.period = start - best.left_size;
            }
        }
        matched = 0;
        x = best.right;
        y = candidate;
    }
    return best;
}

static Delegate *advance(Delegate *node, uint32_t count) {
    while (node && count--)
        node = node->next;
    return node;
}

static int same_prefix(Delegate *a, Delegate *b, uint32_t count) {
    while (count--) {
        if (!same_handler(a, b))
            return 0;
        a = a->next;
        b = b->next;
    }
    return 1;
}

EXPORT(ss_delegate_remove)
Delegate *ss_delegate_remove(Delegate *a, Delegate *b) {
    if (!a || !b)
        return a;
    require(delegate_type(a) == delegate_type(b));
    if (a == b)
        return 0;
    if (!b->next) {
        Delegate *last = 0;
        for (Delegate *node = a; node; node = node->next)
            if (same_handler(node, b))
                last = node;
        return last ? copy_prefix(a, last, last->next) : a;
    }

    // The later maximal suffix gives a critical cut. Compare the right part
    // first. A full right match permits a shift at least as long as the left
    // part, so even checking the left part forwards takes linear total time.
    Factor f = maximal_suffix(b, 0), other = maximal_suffix(b, 1);
    if (other.left_size > f.left_size)
        f = other;
    uint32_t right_size = 0;
    for (Delegate *node = f.right; node; node = node->next)
        ++right_size;
    uint32_t shift = f.period, skip = 0;
    if (same_prefix(b, advance(b, shift), f.left_size))
        skip = right_size - shift;
    else
        shift = f.left_size > right_size ? f.left_size : right_size + 1;

    Delegate *overlap = advance(f.right, skip);
    Delegate *last = 0, *suffix = 0;
    Delegate *start = a, *right = advance(a, f.left_size), *resume = 0;
    while (right) {
        Delegate *x = resume ? resume : right;
        Delegate *y = resume ? overlap : f.right;
        uint32_t step = resume ? skip + 1 : 1;
        while (x && y && same_handler(x, y)) {
            x = x->next;
            y = y->next;
            ++step;
        }
        if (!y) {
            if (resume || same_prefix(start, b, f.left_size)) {
                last = start;
                suffix = x;
            }
            // A periodic match already covers the left part and 'skip'
            // handlers of the next right part, even if the left check failed.
            resume = skip ? x : 0;
            step = shift;
        } else
            resume = 0;
        if (!x)
            break;
        start = advance(start, step);
        right = advance(right, step);
    }
    return last ? copy_prefix(a, last, suffix) : a;
}
