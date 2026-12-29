// Copyright (c) ZeroC, Inc.

#include "Perf.h"
#include "common.h"
#include <Ice/Ice.h>

using namespace std;

class EchoI final : public Perf::Echo
{
public:
    Perf::ByteSeq echo(Perf::ByteSeq payload, const Ice::Current&) final { return payload; }
};

int
main(int argc, char* argv[])
{
    Options o(argc, argv);
    Ice::InitializationData initData;
    initData.properties = make_shared<Ice::Properties>();
    initData.properties->setProperty("Ice.MessageSizeMax", "0"); // the default 1 MB is below the 10 MB payload
    if (o.tls)
    {
        initData.properties->setProperty("IceSSL.CertFile", o.certs + "/server.pem");
        initData.properties->setProperty("IceSSL.KeyFile", o.certs + "/server.key");
        initData.properties->setProperty("IceSSL.VerifyPeer", "0"); // server-only authentication, as in gRPC
    }
    Ice::CommunicatorHolder communicator{initData};
    auto adapter = communicator->createObjectAdapterWithEndpoints(
        "Echo",
        string{o.tls ? "ssl" : "tcp"} + " -h " + o.host + " -p " + to_string(o.port));
    adapter->add(make_shared<EchoI>(), Ice::stringToIdentity("echo"));
    adapter->activate();
    puts("READY");
    fflush(stdout);
    communicator->waitForShutdown();
}
