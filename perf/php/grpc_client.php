<?php
// Copyright (c) ZeroC, Inc.

require __DIR__ . '/common.php'; // starts the workers, and only returns in a worker
require __DIR__ . '/vendor/autoload.php';

$credentials = $o['tls']
    ? Grpc\ChannelCredentials::createSsl(file_get_contents("$o[certs]/ca.pem"))
    : Grpc\ChannelCredentials::createInsecure();
$stub = new Perf\EchoClient("$o[host]:$o[port]", [
    'credentials' => $credentials,
    'grpc.max_receive_message_length' => -1, // the default 4 MB is below the 10 MB payload
]);
$size = $o['payload'];
$payload = new Perf\Payload(['data' => str_repeat("\x5a", $size)]);
runClient($o, function () use ($stub, $payload, $size) {
    [$reply, $status] = $stub->Echo($payload)->wait();
    if ($status->code !== Grpc\STATUS_OK || strlen($reply->getData()) !== $size) {
        throw new Exception("bad reply: $status->details");
    }
});
