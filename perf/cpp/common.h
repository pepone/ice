// Copyright (c) ZeroC, Inc.

#pragma once

#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

struct Options
{
    std::string host = "127.0.0.1";
    int port = 0;
    bool tls = false;
    std::string certs = "certs";
    size_t payload = 0;
    int threads = 1;
    int connections = 1;
    double seconds = 1;
    double warmup = 0.3;

    Options(int argc, char** argv)
    {
        for (int i = 1; i + 1 < argc; i += 2)
        {
            std::string name = argv[i];
            const char* value = argv[i + 1];
            if (name == "--host") host = value;
            else if (name == "--port") port = std::atoi(value);
            else if (name == "--tls") tls = std::atoi(value) != 0;
            else if (name == "--certs") certs = value;
            else if (name == "--payload") payload = std::strtoull(value, nullptr, 10);
            else if (name == "--threads") threads = std::atoi(value);
            else if (name == "--connections") connections = std::atoi(value);
            else if (name == "--seconds") seconds = std::atof(value);
            else if (name == "--warmup") warmup = std::atof(value);
            else
            {
                std::fprintf(stderr, "unknown option %s\n", name.c_str());
                std::exit(2);
            }
        }
    }
};

/// Closed loop: each thread issues its next call when the previous one returns. call(thread) must check the reply.
inline void
runClient(const Options& o, const std::function<void(int)>& call)
{
    using Clock = std::chrono::steady_clock;
    std::mutex mutex;
    std::condition_variable cond;
    int ready = 0;
    bool go = false;
    Clock::time_point stop;
    std::vector<std::vector<float>> samples(static_cast<size_t>(o.threads));

    std::vector<std::thread> threads;
    for (int t = 0; t < o.threads; ++t)
    {
        threads.emplace_back(
            [&, t]
            {
                auto warmupEnd = Clock::now() + std::chrono::duration<double>(o.warmup);
                do
                {
                    call(t);
                } while (Clock::now() < warmupEnd);
                auto& mine = samples[static_cast<size_t>(t)];
                mine.reserve(1 << 16);
                {
                    std::unique_lock lock(mutex);
                    ++ready;
                    cond.notify_all();
                    cond.wait(lock, [&] { return go; });
                }
                auto begin = Clock::now();
                do
                {
                    call(t);
                    auto end = Clock::now();
                    mine.push_back(std::chrono::duration<float, std::micro>(end - begin).count());
                    begin = end;
                } while (begin < stop);
            });
    }
    Clock::time_point start;
    {
        std::unique_lock lock(mutex);
        cond.wait(lock, [&] { return ready == o.threads; });
        std::puts("START");
        std::fflush(stdout);
        start = Clock::now();
        stop = start + std::chrono::duration_cast<Clock::duration>(std::chrono::duration<double>(o.seconds));
        go = true;
        cond.notify_all();
    }
    for (auto& t : threads) t.join();
    double elapsed = std::chrono::duration<double>(Clock::now() - start).count();
    std::puts("END");

    std::vector<float> all;
    for (auto& s : samples) all.insert(all.end(), s.begin(), s.end());
    std::sort(all.begin(), all.end());
    auto pct = [&](double p) { return all[std::min(all.size() - 1, static_cast<size_t>(p * static_cast<double>(all.size())))]; };
    std::printf(
        "{\"calls\":%zu,\"elapsed_s\":%.6f,\"p50_us\":%.2f,\"p99_us\":%.2f}\n",
        all.size(), elapsed, pct(0.5), pct(0.99));
    std::fflush(stdout);
}
