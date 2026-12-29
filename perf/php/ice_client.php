<?php
// Copyright (c) ZeroC, Inc.

require __DIR__ . '/common.php'; // starts the workers, and only returns in a worker
require 'Ice.php';
require __DIR__ . '/generated/Perf.php';

$initData = new Ice\InitializationData();
$initData->properties = Ice\createProperties();
$initData->properties->setProperty('Ice.MessageSizeMax', '0'); // the default 1 MB is below the 10 MB payload
if ($o['tls']) {
    $initData->properties->setProperty('IceSSL.CAs', "$o[certs]/ca.pem");
}
$communicator = Ice\initialize($initData);
$protocol = $o['tls'] ? 'ssl' : 'tcp';
$echo = Perf\EchoPrxHelper::createProxy($communicator, "echo:$protocol -h $o[host] -p $o[port]");
$size = $o['payload'];
$payload = $size == 0 ? [] : array_fill(0, $size, 0x5a);
runClient($o, function () use ($echo, $payload, $size) {
    if (count($echo->echo($payload)) !== $size) {
        throw new Exception('bad reply');
    }
});
$communicator->destroy();
