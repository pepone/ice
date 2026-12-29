<?php
// Copyright (c) ZeroC, Inc.

error_reporting(E_ALL);
set_error_handler(function ($severity, $message, $file, $line) {
    throw new ErrorException($message, 0, $severity, $file, $line);
});

function options(array $argv): array
{
    $o = ['host' => '127.0.0.1', 'port' => 0, 'tls' => 0, 'certs' => 'certs', 'payload' => 0,
        'threads' => 1, 'connections' => 1, 'seconds' => 1.0, 'warmup' => 0.3, 'worker' => 0];
    for ($i = 1; $i + 1 < count($argv); $i += 2) {
        $name = substr($argv[$i], 2);
        if (!array_key_exists($name, $o)) {
            fwrite(STDERR, "unknown option $argv[$i]\n");
            exit(2);
        }
        settype($argv[$i + 1], gettype($o[$name]));
        $o[$name] = $argv[$i + 1];
    }
    return $o;
}

/**
 * Closed loop: each worker issues its next call when the previous one returns. PHP has no threads, so each worker is a
 * process with its own connection, like a PHP-FPM worker. This function starts the workers, which run the same script.
 */
function runWorkers(array $o, array $argv): void
{
    $processes = [];
    $workers = [];
    for ($t = 0; $t < $o['threads']; ++$t) {
        $processes[] = proc_open(
            [PHP_BINARY, ...$argv, '--worker', '1'],
            [['socket'], ['redirect', 0]], // one socket is both the input and the output
            $pipes);
        $workers[] = $pipes[0];
    }

    $read = function (int $size) use ($workers): array {
        $all = [];
        foreach ($workers as $worker) {
            $data = stream_get_contents($worker, $size);
            if (strlen($data) != $size) {
                fwrite(STDERR, "a worker failed\n");
                exit(1);
            }
            $all[] = $data;
        }
        return $all;
    };
    $read(1); // every worker is warm
    echo "START\n";
    $start = hrtime(true); // the monotonic clock, common to all processes
    $stop = $start + (int)($o['seconds'] * 1e9);
    foreach ($workers as $worker) {
        fwrite($worker, pack('q', $stop));
    }
    $counts = array_map(fn($x) => unpack('q', $x)[1], $read(8));
    $elapsed = (hrtime(true) - $start) / 1e9;
    echo "END\n";

    $samples = [];
    foreach ($workers as $i => $worker) {
        array_push($samples, ...unpack('q*', stream_get_contents($worker, 8 * $counts[$i])));
    }
    sort($samples);
    $pct = fn($p) => round($samples[min(count($samples) - 1, (int)($p * count($samples)))] / 1e3, 2);
    usleep(100000); // the workers must be alive while bench.py reads their memory use
    echo json_encode(['calls' => count($samples), 'elapsed_s' => $elapsed, 'p50_us' => $pct(0.5),
        'p99_us' => $pct(0.99)]), "\n";
    foreach ($workers as $i => $worker) {
        fclose($worker);
        proc_close($processes[$i]);
    }
}

/** Runs in a worker. $call makes one call and checks the reply. */
function runClient(array $o, callable $call): void
{
    $end = hrtime(true) + (int)($o['warmup'] * 1e9);
    do {
        $call();
    } while (hrtime(true) < $end);
    fwrite(STDOUT, 'R');
    $stop = unpack('q', stream_get_contents(STDIN, 8))[1];
    $samples = [];
    $begin = hrtime(true);
    do {
        $call();
        $now = hrtime(true);
        $samples[] = $now - $begin;
        $begin = $now;
    } while ($now < $stop);
    fwrite(STDOUT, pack('q', count($samples)));
    fwrite(STDOUT, pack('q*', ...$samples));
    stream_get_contents(STDIN, 1); // returns when the parent closes its end
}

$o = options($argv);
if (!$o['worker']) {
    runWorkers($o, $argv);
    exit(0);
}
