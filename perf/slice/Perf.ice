// Copyright (c) ZeroC, Inc.

#pragma once

["java:identifier:com.zeroc.perf.ice"]
["swift:identifier:PerfIce"]
module Perf
{
    sequence<byte> ByteSeq;

    /// The published workload: the server returns the payload it received.
    interface Echo
    {
        ByteSeq echo(ByteSeq payload);
    }
}
