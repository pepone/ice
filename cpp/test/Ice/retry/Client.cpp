// Copyright (c) ZeroC, Inc.

#include "Ice/Ice.h"
#include "InstrumentationI.h"
#include "Test.h"
#include "TestHelper.h"

#include <chrono>
#include <thread>

#ifndef _WIN32
#    include <arpa/inet.h>
#    include <netinet/in.h>
#    include <poll.h>
#    include <sys/socket.h>
#    include <unistd.h>
#endif

using namespace std;
using namespace Test;

#ifndef _WIN32
namespace
{
    // A server that sends CloseConnection right after ValidateConnection, in the same TCP segment, on its first
    // connection. It replies to one request on its second connection.
    class ClosingServer
    {
    public:
        ClosingServer() : _listenFd(::socket(AF_INET, SOCK_STREAM, 0))
        {
            test(_listenFd != -1);
            sockaddr_in addr{};
            addr.sin_family = AF_INET;
            addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
            socklen_t size = sizeof(addr);
            test(::bind(_listenFd, reinterpret_cast<sockaddr*>(&addr), size) == 0);
            test(::listen(_listenFd, 5) == 0);
            test(::getsockname(_listenFd, reinterpret_cast<sockaddr*>(&addr), &size) == 0);
            _port = ntohs(addr.sin_port);
            _thread = thread([this] { run(); });
        }

        ~ClosingServer()
        {
            _thread.join();
            ::close(_listenFd);
        }

        ClosingServer(const ClosingServer&) = delete;
        ClosingServer& operator=(const ClosingServer&) = delete;

        [[nodiscard]] int port() const { return _port; }

    private:
        // Waits for the socket to be ready for reading, for at most 10 seconds.
        static bool wait(int fd)
        {
            pollfd p{.fd = fd, .events = POLLIN, .revents = 0};
            return ::poll(&p, 1, 10000) == 1;
        }

        static void send(int fd, const vector<unsigned char>& bytes)
        {
            test(::send(fd, bytes.data(), bytes.size(), 0) == static_cast<ssize_t>(bytes.size()));
        }

        void run() const
        {
            const vector<unsigned char> validate{'I', 'c', 'e', 'P', 1, 0, 1, 0, 3, 0, 14, 0, 0, 0};
            unsigned char buf[1024];

            if (!wait(_listenFd))
            {
                return;
            }
            int fd = ::accept(_listenFd, nullptr, nullptr);
            this_thread::sleep_for(chrono::milliseconds(50)); // The client is now waiting for the thread pool.
            vector<unsigned char> validateAndClose{validate};
            validateAndClose.insert(validateAndClose.end(), validate.begin(), validate.end());
            validateAndClose[14 + 8] = 4; // CloseConnection
            send(fd, validateAndClose);
            while (wait(fd) && ::recv(fd, buf, sizeof(buf), 0) > 0)
            {
            }
            ::close(fd);

            if (!wait(_listenFd))
            {
                return;
            }
            fd = ::accept(_listenFd, nullptr, nullptr);
            send(fd, validate);
            if (wait(fd) && ::recv(fd, buf, sizeof(buf), 0) >= 18)
            {
                // The reply to ice_ping: request ID, success, and an empty encapsulation.
                send(fd, {'I', 'c',     'e',     'P',     1,       0, 1, 0, 2, 0, 25, 0, 0,
                          0,   buf[14], buf[15], buf[16], buf[17], 0, 6, 0, 0, 0, 1,  1});
                while (wait(fd) && ::recv(fd, buf, sizeof(buf), 0) > 0)
                {
                }
            }
            ::close(fd);
        }

        const int _listenFd;
        int _port{0};
        thread _thread;
    };

    void testCloseAfterValidate(const Ice::PropertiesPtr& properties)
    {
        cout << "testing retry when the server closes the connection right after its validation... " << flush;
        ClosingServer server;
        Ice::InitializationData initData;
        initData.properties = properties->clone();
        Ice::CommunicatorHolder ich{initData};
        Ice::ObjectPrx proxy{ich.communicator(), "test:tcp -h 127.0.0.1 -p " + to_string(server.port())};
        bool ok = true;
        try
        {
            proxy->ice_invocationTimeout(3000)->ice_ping();
        }
        catch (const Ice::LocalException& ex)
        {
            cerr << ex << endl;
            ok = false;
        }
        ich->destroy();
        test(ok);
        cout << "ok" << endl;
    }
}
#endif

class Client : public Test::TestHelper
{
public:
    void run(int, char**) override;
};

void
Client::run(int argc, char** argv)
{
    initCounts();

    Ice::InitializationData initData;
    initData.properties = createTestProperties(argc, argv);
    initData.observer = getObserver();
    //
    // This test kills connections, so we don't want warnings.
    //
    initData.properties->setProperty("Ice.Warn.Connections", "0");

    // Disable PrintStackTraces otherwise the test can fail on Windows/Debug
    initData.properties->setProperty("Ice.PrintStackTraces", "0");

    initData.properties->setProperty("Ice.RetryIntervals", "0 1 10 1");
    installTransport(initData);
    Ice::CommunicatorHolder ich1 = initialize(initData);

    //
    // Configure a second communicator for the invocation timeout
    // + retry test, we need to configure a large retry interval
    // to avoid time-sensitive failures.
    //
    initData.properties = initData.properties->clone();
    initData.properties->setProperty("Ice.RetryIntervals", "0 1 10000");
    initData.observer = getObserver();
    Ice::CommunicatorHolder ich2 = initialize(initData);

    RetryPrx allTests(const Ice::CommunicatorPtr&, const Ice::CommunicatorPtr&, const string&);
    RetryPrx retry = allTests(
        ich1.communicator(),
        ich2.communicator(),
        "retry:" + TestHelper::getTestEndpoint(ich1->getProperties()));
    retry->shutdown();

#ifndef _WIN32
    testCloseAfterValidate(ich1->getProperties());
#endif
}

DEFINE_TEST(Client)
