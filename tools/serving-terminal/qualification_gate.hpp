#pragma once

// Used only in a disposable qualification build. The serving adapter and
// broker never consume these files as retirement evidence.
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <fstream>
#include <stdexcept>
#include <string>
#include <thread>

namespace air_qualification {
inline std::string root() {
    const char * path = std::getenv("AIR_TERMINAL_QUALIFICATION_DIR");
    if (!path || *path != '/') throw std::runtime_error("qualification directory is required");
    return path;
}

inline bool armed(const std::string & stage) {
    return std::ifstream(root() + "/" + stage + ".arm").good();
}

inline void record(const std::string & grant, const std::string & stage, const std::string & value) {
    const std::string path = root() + "/" + grant + "." + stage;
    std::ofstream pending(path + ".pending");
    pending << value << '\n';
    pending.close();
    if (!pending || std::rename((path + ".pending").c_str(), path.c_str()) != 0) {
        throw std::runtime_error("qualification stage could not be observed");
    }
}

inline void hold(const std::string & grant, const std::string & stage, const std::string & value) {
    const bool wait = armed(stage);
    record(grant, stage, value);
    if (!wait) return;
    const std::string release = root() + "/" + grant + "." + stage + ".release";
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(40);
    while (!std::ifstream(release).good()) {
        if (std::chrono::steady_clock::now() >= deadline) throw std::runtime_error("qualification gate expired");
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
    }
}
} // namespace air_qualification
