// Copyright (c) ZeroC, Inc.

#ifndef ICE_SPIN_CONTROL_H
#define ICE_SPIN_CONTROL_H

#include <algorithm>
#include <atomic>
#include <chrono>
#include <mutex>
#include <thread>

#if defined(_MSC_VER)
#    include <intrin.h>
#endif

namespace IceInternal
{
    /// Decides whether a thread that is about to wait for a socket should first poll this socket for a few
    /// microseconds. Suspending and resuming a thread takes about as long as a round trip on a fast network, so polling
    /// pays off when the next message arrives soon. When it does not, SpinControl quickly stops polling: each
    /// unsuccessful attempt doubles the number of waits before the next attempt. Several threads can call spin
    /// concurrently.
    class SpinControl final
    {
    public:
        /// Polls with the given function until it returns true or the maximum duration is reached.
        /// @param poll The function to call.
        /// @return true if @p poll returned true.
        template<typename Poll> bool spin(Poll poll)
        {
            if (int skip = _skip.load(std::memory_order_relaxed); skip > 0)
            {
                _skip.store(skip - 1, std::memory_order_relaxed);
                return false;
            }

            const Poller poller;
            if (!poller.allowed)
            {
                return false;
            }

            const auto deadline = std::chrono::steady_clock::now() + std::chrono::microseconds(20);
            while (true)
            {
                if (poll())
                {
                    _penalty.store(0, std::memory_order_relaxed);
                    return true;
                }

                const auto now = std::chrono::steady_clock::now();
                if (now >= deadline)
                {
                    break;
                }

                // Leave some time between two calls since each one is usually a system call.
                const auto next = now + std::chrono::nanoseconds(500);
                do
                {
                    pause();
                } while (std::chrono::steady_clock::now() < next);
            }

            const int penalty = std::clamp(_penalty.load(std::memory_order_relaxed) * 2, 1, 256);
            _penalty.store(penalty, std::memory_order_relaxed);
            _skip.store(penalty, std::memory_order_relaxed);
            return false;
        }

        /// Locks a mutex that is usually held for a few microseconds, for example during a system call. Polls this
        /// mutex for a short time before blocking the calling thread.
        /// @param lock The lock, not locked yet.
        static void lock(std::unique_lock<std::mutex>& lock)
        {
            if (lock.try_lock())
            {
                return;
            }

            // Unlike in spin, the number of threads that poll is not limited. Otherwise, the threads that poll would
            // often get the mutex before the threads that are blocked.
            if (maxPollers() > 0)
            {
                const auto deadline = std::chrono::steady_clock::now() + std::chrono::microseconds(7);
                do
                {
                    for (int i = 0; i < 10; ++i)
                    {
                        pause();
                    }
                    if (lock.try_lock())
                    {
                        return;
                    }
                } while (std::chrono::steady_clock::now() < deadline);
            }
            lock.lock();
        }

    private:
        // At most half of the processors poll at any time, and none if there is only one: the other threads, including
        // the peer when it runs on the same host, need a processor to make progress.
        struct Poller
        {
            Poller() noexcept : allowed(_pollers.fetch_add(1, std::memory_order_relaxed) < maxPollers()) {}
            ~Poller() { _pollers.fetch_sub(1, std::memory_order_relaxed); }

            Poller(const Poller&) = delete;
            Poller& operator=(const Poller&) = delete;

            const bool allowed;
        };

        static int maxPollers() noexcept
        {
            static const int value = static_cast<int>(std::thread::hardware_concurrency() / 2);
            return value;
        }

        static void pause() noexcept
        {
#if defined(_MSC_VER) && defined(_M_ARM64)
            __yield();
#elif defined(_MSC_VER)
            _mm_pause();
#elif defined(__x86_64__) || defined(__i386__)
            __builtin_ia32_pause();
#elif defined(__aarch64__)
            __asm__ __volatile__("yield");
#endif
        }

        static inline std::atomic<int> _pollers{0};
        std::atomic<int> _penalty{0};
        std::atomic<int> _skip{0};
    };
}

#endif
