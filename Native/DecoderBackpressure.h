#pragma once

template<typename Status, typename Submit, typename Drain, typename Wait>
Status SubmitDecoderFrame(Status notAccepting, Status noOutput, Submit submit, Drain drain, Wait wait) {
    constexpr int maxDrains = 32;
    constexpr int maxIdleDrains = 3;
    int idleDrains = 0;
    for (int attempt = 0; ; ++attempt) {
        const Status result = submit();
        if (result != notAccepting || attempt == maxDrains || idleDrains == maxIdleDrains)
            return result;

        const Status drained = drain();
        if (drained < 0) return drained;
        if (drained == noOutput) {
            ++idleDrains;
            wait();
        } else {
            idleDrains = 0;
        }
    }
}
