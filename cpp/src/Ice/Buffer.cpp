// Copyright (c) ZeroC, Inc.

#include "Ice/Buffer.h"

#include <algorithm>
#include <array>
#include <chrono>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <mutex>

#if defined(__linux__)
#    include <sys/mman.h>
#endif

using namespace std;
using namespace IceInternal;

namespace
{
    // Keeps a few large memory blocks that are no longer used, for the next large messages. Without this cache, the C
    // library usually returns such a block to the system, and the kernel needs about as much time to provide and
    // initialize its pages again as we need to copy the message.
    class LargeBlockCache final
    {
    public:
        // The minimum capacity of the blocks in this cache.
        static constexpr size_t minCapacity = 1024 * 1024;

        /// Gets a block from this cache.
        /// @param capacity The minimum capacity, updated with the actual capacity of the returned block.
        /// @return The block, or nullptr if there is no suitable block.
        byte* acquire(size_t& capacity) noexcept
        {
            lock_guard lock(_mutex);
            Block* best = nullptr;
            for (auto& block : _blocks)
            {
                if (block.capacity >= capacity && block.capacity / 2 <= capacity &&
                    (!best || block.capacity < best->capacity))
                {
                    best = &block;
                }
            }

            if (!best)
            {
                return nullptr;
            }
            capacity = best->capacity;
            _total -= best->capacity;
            best->capacity = 0;
            return best->buf;
        }

        /// Adds a block to this cache, or frees it when the cache is full.
        void release(byte* buf, size_t capacity) noexcept
        {
            // The system can take back this memory if it needs it.
            advise(buf, capacity, Advice::Free);
            {
                lock_guard lock(_mutex);
                if (_total + capacity <= maxTotal)
                {
                    for (auto& block : _blocks)
                    {
                        if (block.capacity == 0)
                        {
                            block = {buf, capacity, chrono::steady_clock::now()};
                            _total += capacity;
                            return;
                        }
                    }
                }
            }
            ::free(buf);
        }

        /// Frees the blocks that have not been used recently.
        void trim() noexcept
        {
            lock_guard lock(_mutex);
            if (_total > 0)
            {
                const auto limit = chrono::steady_clock::now() - chrono::seconds(10);
                for (auto& block : _blocks)
                {
                    if (block.capacity > 0 && block.releaseTime < limit)
                    {
                        ::free(block.buf);
                        _total -= block.capacity;
                        block.capacity = 0;
                    }
                }
            }
        }

        /// Asks for 2 MB pages instead of 4 KB pages.
        static void useHugePages(byte* buf, size_t capacity) noexcept { advise(buf, capacity, Advice::HugePage); }

        static LargeBlockCache& instance()
        {
            // Never destroyed since static objects can own buffers.
            static auto* cache = new LargeBlockCache;
            return *cache;
        }

    private:
        // The maximum number of bytes in this cache.
        static constexpr size_t maxTotal = 128 * 1024 * 1024;

        struct Block
        {
            byte* buf;
            size_t capacity; // 0 when there is no block.
            chrono::steady_clock::time_point releaseTime;
        };

        enum class Advice : uint8_t
        {
            Free,
            HugePage
        };

        static void
        advise([[maybe_unused]] byte* buf, [[maybe_unused]] size_t capacity, [[maybe_unused]] Advice advice) noexcept
        {
#if defined(__linux__)
            // We only consider the huge pages that are entirely in this block: it's expensive to split a huge page.
            constexpr uintptr_t pageSize = 2 * 1024 * 1024;
            const uintptr_t begin = (reinterpret_cast<uintptr_t>(buf) + pageSize - 1) & ~(pageSize - 1);
            const uintptr_t end = (reinterpret_cast<uintptr_t>(buf) + capacity) & ~(pageSize - 1);
            if (begin < end)
            {
                // It's only an optimization, so we ignore errors.
                madvise(
                    reinterpret_cast<void*>(begin), // NOLINT(performance-no-int-to-ptr)
                    end - begin,
                    advice == Advice::Free ? MADV_FREE : MADV_HUGEPAGE);
            }
#endif
        }

        mutex _mutex;
        array<Block, 32> _blocks{};
        size_t _total{0};
    };

    void freeBlock(byte* buf, size_t capacity) noexcept
    {
        if (capacity >= LargeBlockCache::minCapacity)
        {
            LargeBlockCache::instance().release(buf, capacity);
        }
        else
        {
            ::free(buf);
        }
    }
}

IceInternal::Buffer::Container::Container() noexcept
    : _buf(nullptr),
      _size(0),
      _capacity(0),
      _shrinkCounter(0),
      _owned(true)
{
}

IceInternal::Buffer::Container::Container(const_iterator beg, const_iterator end) noexcept
    : _buf(const_cast<iterator>(beg)),
      _size(static_cast<size_t>(end - beg)),
      _capacity(static_cast<size_t>(end - beg)),
      _shrinkCounter(0),
      _owned(false)
{
}

IceInternal::Buffer::Container::Container(const vector<value_type>& v) noexcept : _shrinkCounter(0)
{
    if (v.empty())
    {
        _buf = nullptr;
        _size = 0;
        _capacity = 0;
        _owned = true;
    }
    else
    {
        _buf = const_cast<value_type*>(v.data());
        _size = v.size();
        _capacity = _size;
        _owned = false;
    }
}

IceInternal::Buffer::Container::Container(Container& other, bool adopt) noexcept
{
    if (adopt)
    {
        _buf = other._buf;
        _size = other._size;
        _capacity = other._capacity;
        _shrinkCounter = other._shrinkCounter;
        _owned = other._owned;

        other._buf = nullptr;
        other._size = 0;
        other._capacity = 0;
        other._shrinkCounter = 0;
        other._owned = true;
    }
    else
    {
        _buf = other._buf;
        _size = other._size;
        _capacity = other._capacity;
        _shrinkCounter = 0;
        _owned = false;
    }
}

IceInternal::Buffer::Container::Container(Container&& other) noexcept
    : _buf(other._buf),
      _size(other._size),
      _capacity(other._capacity),
      _shrinkCounter(other._shrinkCounter),
      _owned(other._owned)
{
    // Reset other to default state.
    other._buf = nullptr;
    other._size = 0;
    other._capacity = 0;
    other._shrinkCounter = 0;
    other._owned = true;
}

IceInternal::Buffer::Container&
IceInternal::Buffer::Container::operator=(Container&& other) noexcept
{
    if (this != &other)
    {
        // If we own the buffer, free it first.
        if (_owned)
        {
            freeBlock(_buf, _capacity);
        }
        _buf = other._buf;
        _size = other._size;
        _capacity = other._capacity;
        _shrinkCounter = other._shrinkCounter;
        _owned = other._owned;

        // Reset other to default state.
        other._buf = nullptr;
        other._size = 0;
        other._capacity = 0;
        other._shrinkCounter = 0;
        other._owned = true;
    }
    return *this;
}

IceInternal::Buffer::Container::~Container()
{
    if (_owned)
    {
        freeBlock(_buf, _capacity);
    }
}

void
IceInternal::Buffer::Container::swap(Container& other) noexcept
{
    std::swap(_buf, other._buf);
    std::swap(_size, other._size);
    std::swap(_capacity, other._capacity);
    std::swap(_shrinkCounter, other._shrinkCounter);
    std::swap(_owned, other._owned);
}

void
IceInternal::Buffer::Container::clear()
{
    if (_owned)
    {
        freeBlock(_buf, _capacity);
    }

    _buf = nullptr;
    _size = 0;
    _capacity = 0;
    _shrinkCounter = 0;
    _owned = true;
}

void
IceInternal::Buffer::Container::reserve(size_type n)
{
    size_type c = _capacity;
    if (n > _capacity)
    {
        _capacity = std::max<size_type>(n, 2 * _capacity);
        _capacity = std::max<size_type>(static_cast<size_type>(240), _capacity);
    }
    else if (n < _capacity)
    {
        _capacity = n;
    }
    else
    {
        return;
    }

    pointer p;
    if (_capacity > c && _capacity >= LargeBlockCache::minCapacity)
    {
        size_type capacity = _capacity;
        p = LargeBlockCache::instance().acquire(capacity);
        if (p)
        {
            if (_size > 0)
            {
                ::memcpy(p, _buf, _size);
            }
            if (_owned)
            {
                freeBlock(_buf, c);
            }
            _buf = p;
            _capacity = capacity;
            _owned = true;
            return;
        }
    }

    if (_owned)
    {
        p = reinterpret_cast<pointer>(::realloc(_buf, _capacity));
    }
    else
    {
        p = reinterpret_cast<pointer>(::malloc(_capacity));
        if (p)
        {
            ::memcpy(p, _buf, _size);
            _owned = true;
        }
    }

    if (!p)
    {
        _capacity = c; // Restore the previous capacity.
        throw std::bad_alloc();
    }

    _buf = p;

    if (_capacity >= LargeBlockCache::minCapacity)
    {
        LargeBlockCache::useHugePages(_buf, _capacity);
    }
}

void
IceInternal::Buffer::releaseUnusedMemory() noexcept
{
    LargeBlockCache::instance().trim();
}
