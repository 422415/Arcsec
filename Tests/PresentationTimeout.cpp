#include "../Native/PresentationTimeout.h"
#include <cassert>

int main() {
    using namespace std::chrono_literals;
    const auto start = std::chrono::steady_clock::time_point{};
    PresentationTimeout watchdog;
    assert(!watchdog.Observe(start, true));
    assert(!watchdog.Observe(start + 499ms, true));
    assert(watchdog.Observe(start + 500ms, true));
    assert(!watchdog.Observe(start + 501ms, false));
    assert(!watchdog.Observe(start + 5s, true));
    assert(!watchdog.Observe(start + 5100ms, false));
    assert(!watchdog.Observe(start + 10s, true));
    assert(watchdog.Observe(start + 10500ms, true));
}
