// Copyright (c) ZeroC, Inc.

// Uses the callback API, which gRPC's performance guide recommends for C++ servers.

#include "common.h"
#include "perf.grpc.pb.h"
#include <fstream>
#include <grpcpp/grpcpp.h>
#include <sstream>

using namespace std;

static string
readFile(const string& path)
{
    ifstream in(path);
    stringstream s;
    s << in.rdbuf();
    return s.str();
}

class EchoService final : public perf::Echo::CallbackService
{
    grpc::ServerUnaryReactor*
    Echo(grpc::CallbackServerContext* context, const perf::Payload* request, perf::Payload* response) final
    {
        // Move rather than copy the payload into the reply.
        response->set_allocated_data(const_cast<perf::Payload*>(request)->release_data());
        auto* reactor = context->DefaultReactor();
        reactor->Finish(grpc::Status::OK);
        return reactor;
    }
};

int
main(int argc, char* argv[])
{
    Options o(argc, argv);
    shared_ptr<grpc::ServerCredentials> credentials = grpc::InsecureServerCredentials();
    if (o.tls)
    {
        grpc::SslServerCredentialsOptions ssl;
        ssl.pem_key_cert_pairs.push_back({readFile(o.certs + "/server.key"), readFile(o.certs + "/server.pem")});
        credentials = grpc::SslServerCredentials(ssl);
    }
    EchoService service;
    grpc::ServerBuilder builder;
    builder.SetMaxReceiveMessageSize(-1); // the default 4 MB is below the 10 MB payload
    builder.AddListeningPort(o.host + ":" + to_string(o.port), credentials);
    builder.RegisterService(&service);
    auto server = builder.BuildAndStart();
    puts("READY");
    fflush(stdout);
    server->Wait();
}
