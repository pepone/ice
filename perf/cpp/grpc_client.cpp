// Copyright (c) ZeroC, Inc.

#include "common.h"
#include "perf.grpc.pb.h"
#include <fstream>
#include <grpcpp/grpcpp.h>
#include <sstream>

using namespace std;

int
main(int argc, char* argv[])
{
    Options o(argc, argv);
    shared_ptr<grpc::ChannelCredentials> credentials = grpc::InsecureChannelCredentials();
    if (o.tls)
    {
        ifstream in(o.certs + "/ca.pem");
        stringstream s;
        s << in.rdbuf();
        grpc::SslCredentialsOptions ssl;
        ssl.pem_root_certs = s.str();
        credentials = grpc::SslCredentials(ssl);
    }
    vector<unique_ptr<perf::Echo::Stub>> stubs;
    for (int i = 0; i < o.connections; ++i)
    {
        grpc::ChannelArguments args;
        args.SetMaxReceiveMessageSize(-1); // the default 4 MB is below the 10 MB payload
        args.SetInt(GRPC_ARG_USE_LOCAL_SUBCHANNEL_POOL, 1); // one connection per channel
        stubs.push_back(
            perf::Echo::NewStub(grpc::CreateCustomChannel("127.0.0.1:" + to_string(o.port), credentials, args)));
    }
    perf::Payload payload;
    payload.set_data(string(o.payload, '\x5a'));
    runClient(
        o,
        [&](int t)
        {
            grpc::ClientContext context;
            perf::Payload reply;
            auto status = stubs[static_cast<size_t>(t % o.connections)]->Echo(&context, payload, &reply);
            if (!status.ok() || reply.data().size() != payload.data().size())
            {
                fprintf(stderr, "%s\n", status.error_message().c_str());
                abort();
            }
        });
}
