#pragma once

#include <array>
#include <cstdint>
#include <cstdlib>
#include <fstream>
#include <memory>
#include <mutex>
#include <sstream>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <vector>

#ifdef __linux__
#include <cerrno>
#include <cstring>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>
#endif

namespace air_terminal {

inline const char * endpoint() {
    const auto * value = std::getenv("AIR_SERVING_TERMINAL_SOCKET");
    return value && *value ? value : nullptr;
}

inline std::uint8_t request_kind(const std::string & method, const std::string & path) {
    if (method == "GET" && path == "/v1/models") return 2;
    if (method == "GET" && path == "/props") return 3;
    if (method == "POST" && path == "/v1/chat/completions") return 4;
    return 0;
}

inline void put_be(std::uint8_t * out, std::uint64_t value, std::size_t size) {
    while (size != 0) {
        out[--size] = static_cast<std::uint8_t>(value);
        value >>= 8;
    }
}

class use {
    enum class phase { pending, active, submitted, cancelled, released };

    std::mutex gate_;
    std::unordered_map<int, phase> legs_;
    std::array<std::uint8_t, 16> grant_{};
    std::uint64_t start_ = 0;
    std::uint32_t pid_ = 0;
    std::uint32_t submitted_ = 0;
    int peer_ = -1;
    std::uint8_t kind_ = 0;
    bool sealed_ = false;
    bool cancelled_ = false;

    use() = default;

#ifdef __linux__
    static std::uint64_t process_start() {
        std::ifstream stat("/proc/self/stat");
        std::string line;
        if (!std::getline(stat, line)) return 0;
        const auto end = line.rfind(')');
        if (end == std::string::npos) return 0;
        std::istringstream fields(line.substr(end + 1));
        std::string field;
        for (int index = 0; index < 19; ++index) {
            if (!(fields >> field) || (index == 0 && (field == "Z" || field == "X"))) return 0;
        }
        std::uint64_t start = 0;
        fields >> start;
        return start;
    }

    static bool transfer(int fd, std::uint8_t * bytes, std::size_t length, bool write) {
        while (length != 0) {
            const auto count = write ? ::send(fd, bytes, length, MSG_NOSIGNAL) : ::recv(fd, bytes, length, 0);
            if (count < 0 && errno == EINTR) continue;
            if (count <= 0) return false;
            bytes += count;
            length -= static_cast<std::size_t>(count);
        }
        return true;
    }
#endif

    void close_peer() {
#ifdef __linux__
        if (peer_ >= 0) ::close(peer_);
#endif
        peer_ = -1;
    }

    void publish_if_settled() {
        if (!sealed_ || peer_ < 0) return;
        for (const auto & leg : legs_) {
            if (leg.second != phase::cancelled && leg.second != phase::released) return;
        }
#ifdef __linux__
        if (kind_ != 4 || (submitted_ != 0 && process_start() == start_)) {
            std::array<std::uint8_t, 32> proof{};
            std::memcpy(proof.data(), grant_.data(), grant_.size());
            if (kind_ == 4) {
                put_be(proof.data() + 16, pid_, 4);
                put_be(proof.data() + 20, start_, 8);
                put_be(proof.data() + 28, submitted_, 4);
            }
            transfer(peer_, proof.data(), proof.size(), true);
        }
#endif
        close_peer();
    }

public:
    ~use() { close_peer(); }

    static std::shared_ptr<use> begin(int accepted, const char * path, std::uint8_t kind) {
#ifdef __linux__
        if (kind < 2 || kind > 4) return {};
        std::shared_ptr<use> result(new use);
        sockaddr_un address{};
        address.sun_family = AF_UNIX;
        const auto path_length = std::strlen(path);
        if (path_length == 0 || path_length >= sizeof(address.sun_path)) return {};
        std::memcpy(address.sun_path, path, path_length + 1);
        struct stat identity{};
        std::uint64_t cookie = 0;
        socklen_t cookie_length = sizeof(cookie);
        if (::fstat(accepted, &identity) != 0 || !S_ISSOCK(identity.st_mode) || identity.st_ino == 0 ||
                ::getsockopt(accepted, SOL_SOCKET, SO_COOKIE, &cookie, &cookie_length) != 0 ||
                cookie_length != sizeof(cookie) || cookie == 0) return {};
        result->peer_ = ::socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
        result->kind_ = kind;
        result->pid_ = static_cast<std::uint32_t>(::getpid());
        result->start_ = process_start();
        const timeval timeout{5, 0};
        if (result->peer_ < 0 || result->start_ == 0 ||
                ::setsockopt(result->peer_, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) != 0 ||
                ::setsockopt(result->peer_, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout)) != 0 ||
                ::connect(result->peer_, reinterpret_cast<sockaddr *>(&address), sizeof(address)) != 0) return {};
        std::array<std::uint8_t, 18> header{1, kind};
        put_be(header.data() + 2, identity.st_ino, 8);
        put_be(header.data() + 10, cookie, 8);
        if (!transfer(result->peer_, header.data(), header.size(), true) ||
                !transfer(result->peer_, result->grant_.data(), result->grant_.size(), false)) return {};
        return result;
#else
        (void) accepted; (void) path; (void) kind;
        return {};
#endif
    }

    void register_legs(const std::vector<int> & ids) {
        const std::lock_guard<std::mutex> lock(gate_);
        if (sealed_ || cancelled_ || peer_ < 0 || kind_ != 4 || ids.empty() || !legs_.empty()) {
            close_peer();
            throw std::runtime_error("native terminal refused task registration");
        }
        for (int id : ids) {
            if (!legs_.emplace(id, phase::pending).second) {
                close_peer();
                throw std::runtime_error("duplicate native terminal task");
            }
        }
    }

    bool start(int parent, const std::vector<int> & children) {
        const std::lock_guard<std::mutex> lock(gate_);
        if (sealed_ || cancelled_ || peer_ < 0) return false;
        const auto pending = [this](int id) {
            const auto leg = legs_.find(id);
            return leg != legs_.end() && leg->second == phase::pending;
        };
        if (!pending(parent)) return false;
        for (int id : children) {
            if (!pending(id)) return false;
        }
        legs_.at(parent) = phase::active;
        for (int id : children) legs_.at(id) = phase::active;
        return true;
    }

    void submitted(int id) {
        const std::lock_guard<std::mutex> lock(gate_);
        const auto leg = legs_.find(id);
        if (leg != legs_.end() && leg->second == phase::active) {
            leg->second = phase::submitted;
            ++submitted_;
        }
    }

    void cancel_pending() {
        const std::lock_guard<std::mutex> lock(gate_);
        cancelled_ = true;
        for (auto & leg : legs_) {
            if (leg.second == phase::pending) leg.second = phase::cancelled;
        }
        publish_if_settled();
    }

    void released(int id) {
        const std::lock_guard<std::mutex> lock(gate_);
        const auto leg = legs_.find(id);
        if (leg != legs_.end() && (leg->second == phase::active || leg->second == phase::submitted)) {
            leg->second = phase::released;
            publish_if_settled();
        }
    }

    void seal() {
        const std::lock_guard<std::mutex> lock(gate_);
        sealed_ = true;
        publish_if_settled();
    }

    void fail() {
        const std::lock_guard<std::mutex> lock(gate_);
        close_peer();
    }
};
} // namespace air_terminal
