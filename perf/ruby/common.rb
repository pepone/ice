# Copyright (c) ZeroC, Inc.
require 'json'

def options
  o = { host: '127.0.0.1', port: 0, tls: 0, certs: 'certs', payload: 0,
        threads: 1, connections: 1, seconds: 1.0, warmup: 0.3 }
  ARGV.each_slice(2) do |name, value|
    key = name.delete_prefix('--').to_sym
    o[key] =
      case o.fetch(key)
      when Integer then Integer(value)
      when Float then Float(value)
      else value
      end
  end
  o
end

def now
  Process.clock_gettime(Process::CLOCK_MONOTONIC)
end

# Closed loop: each thread issues its next call when the previous one returns. The block gets the thread number, makes
# one call and checks the reply.
def run_client(o)
  $stdout.sync = true
  Thread.abort_on_exception = true
  ready = Queue.new
  go = Array.new(o[:threads]) { Queue.new }
  threads = Array.new(o[:threads]) do |t|
    Thread.new do
      finish = now + o[:warmup]
      loop do
        yield t
        break if now >= finish
      end
      samples = []
      ready << true
      stop = go[t].pop
      start = now
      loop do
        yield t
        finish = now
        samples << (finish - start)
        start = finish
        break if finish >= stop
      end
      samples
    end
  end
  threads.each { ready.pop }
  puts 'START'
  start = now
  go.each { |q| q << (start + o[:seconds]) }
  threads.each(&:join)
  elapsed = now - start
  puts 'END'
  samples = threads.flat_map(&:value).sort
  pct = ->(p) { (samples[[samples.size - 1, (p * samples.size).to_i].min] * 1e6).round(2) }
  puts JSON.generate(calls: samples.size, elapsed_s: elapsed, p50_us: pct[0.5], p99_us: pct[0.99])
end
