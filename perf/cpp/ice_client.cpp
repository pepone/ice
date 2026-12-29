// Copyright (c) ZeroC, Inc.

#include "Perf.h"
#include "common.h"
#include <Ice/Ice.h>

using namespace std;

int
main(int argc, char* argv[])
{
    Options o(argc, argv);
    Ice::InitializationData initData;
    initData.properties = make_shared<Ice::Properties>();
    initData.properties->setProperty("Ice.MessageSizeMax", "0"); // the default 1 MB is below the 10 MB payload
    if (o.tls)
    {
        initData.properties->setProperty("IceSSL.CAs", o.certs + "/ca.pem");
    }
    Ice::CommunicatorHolder communicator{initData};
    string endpoint = string{"echo:"} + (o.tls ? "ssl" : "tcp") + " -h " + o.host + " -p " + to_string(o.port);
    vector<Perf::EchoPrx> proxies;
    for (int i = 0; i < o.connections; ++i)
    {
        proxies.push_back(Perf::EchoPrx{communicator.communicator(), endpoint}->ice_connectionId(to_string(i)));
    }
    const Perf::ByteSeq payload(o.payload, byte{0x5a});
    runClient(
        o,
        [&](int t)
        {
            auto reply = proxies[static_cast<size_t>(t % o.connections)]->echo(payload);
            if (reply.size() != payload.size())
            {
                abort();
            }
        });
}
