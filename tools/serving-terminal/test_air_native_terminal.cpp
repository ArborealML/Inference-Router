#include "air_native_terminal.hpp"

#include <algorithm>
#include <cassert>
#include <cstdio>
#include <future>

namespace {

class fd {
    int number_;

public:
    explicit fd(int number) : number_(number) { assert(number_ >= 0); }
    ~fd() { ::close(number_); }
    fd(const fd &) = delete;
    fd & operator=(const fd &) = delete;
    operator int() const { return number_; }
};

class original {
    const std::array<std::uint8_t, 16> grant_{3, 8, 13, 21};
    std::string socket_directory_;
    int broker_peer_ = -1;

    static void read_exact(int peer, std::uint8_t * bytes, std::size_t size) {
        while (size != 0) {
            const auto received = ::recv(peer, bytes, size, 0);
            assert(received > 0);
            bytes += received;
            size -= static_cast<std::size_t>(received);
        }
    }

public:
    std::shared_ptr<air_terminal::use> use;

    explicit original(std::uint8_t kind) {
        char directory[] = "/tmp/air-native-terminal-test.XXXXXX";
        const auto * published = ::mkdtemp(directory);
        assert(published);
        socket_directory_ = published;
        auto path = socket_directory_ + "/terminal";
        fd authority(::socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0));
        sockaddr_un address{};
        address.sun_family = AF_UNIX;
        std::memcpy(address.sun_path, path.c_str(), path.size() + 1);
        assert(::bind(authority, reinterpret_cast<sockaddr *>(&address), sizeof(address)) == 0);
        assert(::listen(authority, 1) == 0);

        int connected[2];
        assert(::socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, connected) == 0);
        const fd captured(connected[0]);
        const fd caller(connected[1]);
        auto begin = std::async(std::launch::async, [&] { return air_terminal::use::begin(captured, path.c_str(), kind); });
        broker_peer_ = ::accept(authority, nullptr, nullptr);
        assert(broker_peer_ >= 0);
        const timeval timeout{2, 0};
        assert(::setsockopt(broker_peer_, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) == 0);
        struct stat identity{};
        std::uint64_t cookie = 0;
        socklen_t size = sizeof(cookie);
        assert(::fstat(captured, &identity) == 0);
        assert(::getsockopt(captured, SOL_SOCKET, SO_COOKIE, &cookie, &size) == 0);
        std::array<std::uint8_t, 18> expected{1, kind}, actual{};
        air_terminal::put_be(expected.data() + 2, identity.st_ino, 8);
        air_terminal::put_be(expected.data() + 10, cookie, 8);
        read_exact(broker_peer_, actual.data(), actual.size());
        assert(expected == actual);
        assert(::send(broker_peer_, grant_.data(), grant_.size(), MSG_NOSIGNAL) == static_cast<long>(grant_.size()));
        use = begin.get();
        assert(use);
    }

    ~original() {
        if (broker_peer_ >= 0) ::close(broker_peer_);
        ::unlink((socket_directory_ + "/terminal").c_str());
        ::rmdir(socket_directory_.c_str());
    }

    void expect_pending() const {
        char byte;
        assert(::recv(broker_peer_, &byte, 1, MSG_DONTWAIT) == -1);
        assert(errno == EAGAIN || errno == EWOULDBLOCK);
    }

    void expect_receipt(std::uint32_t legs) const {
        std::array<std::uint8_t, 32> proof{};
        read_exact(broker_peer_, proof.data(), proof.size());
        assert(std::equal(grant_.begin(), grant_.end(), proof.begin()));
        std::array<std::uint8_t, 4> count{};
        air_terminal::put_be(count.data(), legs, count.size());
        assert(std::equal(count.begin(), count.end(), proof.begin() + 28));
        const bool lifetime_present = std::any_of(proof.begin() + 16, proof.begin() + 28,
            [](auto byte) { return byte != 0; });
        assert(lifetime_present == (legs != 0));
        expect_closed();
    }

    void expect_closed() const {
        char byte;
        assert(::recv(broker_peer_, &byte, 1, 0) == 0);
    }
};
} // namespace

int main() {
    {
        original models(2);
        models.use->seal();
        models.expect_receipt(0);
    }
    {
        original app(4);
        app.use->register_legs({1, 2});
        assert(app.use->start(1, {}));
        app.use->submitted(1);
        app.use->cancel_pending();
        assert(!app.use->start(2, {})); // The cancelled task may still exist in the native yielded worker.
        app.use->seal();
        app.expect_pending();
        app.use->released(2);
        app.expect_pending();
        app.use->released(1);
        app.use->released(1);
        app.expect_receipt(1);
    }
    {
        original app(4);
        app.use->register_legs({3, 4});
        assert(app.use->start(3, {4}));
        app.use->submitted(3);
        app.use->submitted(4);
        app.use->released(3);
        app.use->seal();
        app.expect_pending();
        app.use->released(4);
        app.expect_receipt(2);
    }
    {
        original queued(4);
        queued.use->register_legs({5});
        queued.use->cancel_pending();
        queued.use->seal();
        assert(!queued.use->start(5, {}));
        queued.expect_closed();
    }
    {
        original failed(4);
        failed.use->register_legs({6});
        assert(failed.use->start(6, {}));
        failed.use->submitted(6);
        failed.use->seal();
        failed.use->fail();
        failed.use->released(6);
        failed.expect_closed();
    }
    std::puts("5 native terminal controls passed");
    return 0;
}
