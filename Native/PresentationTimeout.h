#pragma once
#include <chrono>
#include <optional>

class PresentationTimeout {
    using Clock = std::chrono::steady_clock;
    std::optional<Clock::time_point> busySince;

public:
    bool Observe(Clock::time_point now, bool busy) {
        if (!busy) {
            busySince.reset();
            return false;
        }
        if (!busySince) busySince = now;
        return now - *busySince >= std::chrono::milliseconds(500);
    }
};
