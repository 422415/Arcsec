#include "../Native/DecoderBackpressure.h"
#include <cassert>

int main() {
    constexpr int accepted = 0, noOutput = 1, busy = -1, failed = -2;
    int queued = 3, submissions = 0, waits = 0;
    auto submit = [&] { ++submissions; return queued ? busy : accepted; };
    auto wait = [&] { ++waits; };
    assert(SubmitDecoderFrame(busy, noOutput, submit, [&] { --queued; return accepted; }, wait) == accepted);
    assert(queued == 0 && submissions == 4 && waits == 0);

    queued = 1;
    submissions = 0;
    assert(SubmitDecoderFrame(busy, noOutput, submit, [&] {
        if (!waits) return noOutput;
        --queued;
        return accepted;
    }, wait) == accepted);
    assert(queued == 0 && submissions == 3 && waits == 1);

    queued = 1;
    submissions = waits = 0;
    assert(SubmitDecoderFrame(busy, noOutput, submit, [&] { return noOutput; }, wait) == busy);
    assert(submissions == 4 && waits == 3);

    queued = 100;
    assert(SubmitDecoderFrame(busy, noOutput, submit, [&] { --queued; return accepted; }, wait) == busy);
    assert(queued == 68);
    assert(SubmitDecoderFrame(busy, noOutput, submit, [&] { return failed; }, wait) == failed);
}
