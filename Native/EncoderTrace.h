#pragma once
#include <d3d11.h>
#include <wrl/client.h>
#include <cstdio>
#include <memory>
#include <new>

namespace {
using Microsoft::WRL::ComPtr;

// Enabled only for a diagnostic run. QPC stays on the host; sample PTS joins
// an input to its compressed packet even if an MFT delays or reorders output.
struct TraceInput {
    LONGLONG pts{}, present{}, acquire{}, acquired{}, copy{}, copied{}, alloc{}, allocated{},
        blit{}, converted{}, submit{}, submitted{};
    UINT accumulated{}, wgcId{};
    char kind = 'R'; // D: DXGI update, W: WGC update, P: pointer-only acquisition, R: cached desktop
    double gpuCopyUs = -1, gpuBlitUs = -1;
};
struct TracePacket {
    LONGLONG pts = -1, lastEmpty{}, pull{}, copied{}, returned{};
    UINT bytes{};
};

// Owned by the frame pool callback's shared Pending state. The callback and
// consumer update it under the same lock as the single pending surface.
struct WgcArrivalTrace {
    static constexpr unsigned Limit = 16384;
    struct Event { LONGLONG source100ns, callback, published, picked, replaced; };
    Event rows[Limit];
    FILE* file = nullptr;
    FILE* secondsFile = nullptr;
    LONGLONG frequency = 0;
    unsigned count = 0, pending = 0;

    void Publish(LONGLONG source100ns, LONGLONG callback, LONGLONG now) {
        if (pending) rows[pending - 1].replaced = now;
        pending = 0;
        if (count == Limit) return;
        rows[count++] = {source100ns, callback, now, 0, 0};
        pending = count;
    }
    unsigned Pick(LONGLONG now) {
        const auto id = pending;
        if (id) rows[id - 1].picked = now;
        pending = 0;
        return id;
    }
    void WritePickupSeconds() const {
        if (!secondsFile) return;
        fprintf(secondsFile, "second,picked,over_2ms,worst_ticks,worst_wgc_id\n");
        LONGLONG second = -1, worst = -1;
        unsigned picks = 0, late = 0, worstId = 0;
        auto flush = [&] {
            if (picks) fprintf(secondsFile, "%lld,%u,%u,%lld,%u\n", second, picks, late, worst, worstId);
        };
        for (unsigned i = 0; i < count; ++i) {
            const auto& e = rows[i];
            if (!e.picked) continue;
            const auto bucket = (e.picked - rows[0].published) / frequency;
            if (bucket != second) {
                flush();
                second = bucket;
                picks = late = 0;
                worst = -1;
            }
            const auto delay = e.picked - e.callback;
            ++picks;
            if (delay > frequency / 500) ++late;
            if (delay > worst) { worst = delay; worstId = i + 1; }
        }
        flush();
        fclose(secondsFile);
    }
    ~WgcArrivalTrace() {
        if (!file) return;
        fprintf(file, "hz,wgc_id,source_100ns,callback_qpc,published_qpc,picked_qpc,replaced_qpc\n");
        for (unsigned i = 0; i < count; ++i) {
            const auto& e = rows[i];
            fprintf(file, "%lld,%u,%lld,%lld,%lld,%lld,%lld\n", frequency, i + 1, e.source100ns,
                e.callback, e.published, e.picked, e.replaced);
        }
        fclose(file);
        WritePickupSeconds();
    }
};

class EncoderTrace {
    static constexpr unsigned Limit = 16384;
    TraceInput inputs[Limit];
    TracePacket packets[Limit];
    unsigned inputCount = 0, packetCount = 0;
    FILE *inputFile = nullptr, *packetFile = nullptr, *statsFile = nullptr;
    ID3D11DeviceContext* context = nullptr; // Encoder owns the context until after trace destruction.
    struct Query {
        ComPtr<ID3D11Query> clock, start, end;
        double* result = nullptr;
    } queries[8];
    LONGLONG frequency = 0;

    void Collect() {
        for (auto& q : queries) {
            if (!q.result) continue;
            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT clock{};
            UINT64 start = 0, end = 0;
            constexpr UINT flags = D3D11_ASYNC_GETDATA_DONOTFLUSH;
            if (context->GetData(q.clock.Get(), &clock, sizeof(clock), flags) != S_OK ||
                context->GetData(q.start.Get(), &start, sizeof(start), flags) != S_OK ||
                context->GetData(q.end.Get(), &end, sizeof(end), flags) != S_OK) continue;
            if (!clock.Disjoint && clock.Frequency && end >= start)
                *q.result = 1e6 * static_cast<double>(end - start) / clock.Frequency;
            q.result = nullptr;
        }
    }
public:
    std::unique_ptr<WgcArrivalTrace> wgcArrivals;
    LONGLONG lastEmpty = 0;
    unsigned polls = 0, needInput = 0, haveOutput = 0, captureCalls = 0, captureTimeouts = 0;
    static LONGLONG Now() {
        LARGE_INTEGER timestamp;
        QueryPerformanceCounter(&timestamp);
        return timestamp.QuadPart;
    }
    static std::unique_ptr<EncoderTrace> Open(ID3D11Device* device, ID3D11DeviceContext* context, bool wgc) {
        wchar_t dir[MAX_PATH], path[MAX_PATH];
        const DWORD n = GetEnvironmentVariableW(L"LANSHARE_FRAME_TRACE_DIR", dir, MAX_PATH);
        if (!n || n >= MAX_PATH) return {};
        std::unique_ptr<EncoderTrace> t(new (std::nothrow) EncoderTrace);
        if (!t) return {};
        const auto stamp = Now();
        auto open = [&](const wchar_t* suffix, FILE** file) {
            return _snwprintf_s(path, _countof(path), _TRUNCATE, L"%ls\\lan-share-%lu-%lld-%ls.csv", dir, GetCurrentProcessId(), stamp, suffix) > 0 &&
                _wfopen_s(file, path, L"wb") == 0;
        };
        if (!open(L"inputs", &t->inputFile) || !open(L"packets", &t->packetFile) ||
            !open(L"stats", &t->statsFile)) return {};
        LARGE_INTEGER frequency;
        QueryPerformanceFrequency(&frequency);
        t->frequency = frequency.QuadPart;
        if (wgc) {
            t->wgcArrivals.reset(new (std::nothrow) WgcArrivalTrace);
            if (!t->wgcArrivals || !open(L"arrivals", &t->wgcArrivals->file)) return {};
            t->wgcArrivals->frequency = frequency.QuadPart;
            open(L"pickup-seconds", &t->wgcArrivals->secondsFile);
        }
        t->context = context;
        for (auto& q : t->queries) {
            D3D11_QUERY_DESC desc{D3D11_QUERY_TIMESTAMP_DISJOINT, 0};
            if (FAILED(device->CreateQuery(&desc, &q.clock))) break;
            desc.Query = D3D11_QUERY_TIMESTAMP;
            if (FAILED(device->CreateQuery(&desc, &q.start)) || FAILED(device->CreateQuery(&desc, &q.end))) break;
        }
        return t;
    }
    TraceInput* Input(LONGLONG pts) {
        if (inputCount >= Limit) return nullptr;
        auto& row = inputs[inputCount];
        row = {};
        row.pts = pts;
        return &row;
    }
    void CommitInput() { ++inputCount; }
    TracePacket* Packet() { return packetCount < Limit ? &packets[packetCount++] : nullptr; }
    Query* StartGpu(double& result) {
        if (inputCount % 8) return nullptr;
        Collect();
        for (auto& q : queries) {
            if (q.result || !q.end) continue;
            q.result = &result;
            context->Begin(q.clock.Get());
            context->End(q.start.Get());
            return &q;
        }
        return nullptr;
    }
    void EndGpu(Query* q) {
        if (!q) return;
        context->End(q->end.Get());
        context->End(q->clock.Get());
    }
    ~EncoderTrace() {
        if (context) Collect();
        if (statsFile) {
            fprintf(statsFile, "polls,need_input_events,have_output_events,capture_calls,capture_timeouts\n%u,%u,%u,%u,%u\n",
                polls, needInput, haveOutput, captureCalls, captureTimeouts);
            fclose(statsFile);
        }
        if (inputFile) {
            fprintf(inputFile, "hz,pts,kind,accumulated,present,acquire,acquired,copy,copied,alloc,allocated,blit,converted,submit,submitted,gpu_copy_us,gpu_blit_us,wgc_id\n");
            for (unsigned i = 0; i < inputCount; ++i) {
                const auto& r = inputs[i];
                fprintf(inputFile, "%lld,%lld,%c,%u,%lld,%lld,%lld,%lld,%lld,%lld,%lld,%lld,%lld,%lld,%lld,%.3f,%.3f,%u\n",
                    frequency, r.pts, r.kind, r.accumulated, r.present, r.acquire, r.acquired, r.copy, r.copied, r.alloc,
                    r.allocated, r.blit, r.converted, r.submit, r.submitted, r.gpuCopyUs, r.gpuBlitUs, r.wgcId);
            }
            fclose(inputFile);
        }
        if (packetFile) {
            fprintf(packetFile, "hz,pts,last_empty,pull,copied,returned,bytes\n");
            for (unsigned i = 0; i < packetCount; ++i) {
                const auto& p = packets[i];
                fprintf(packetFile, "%lld,%lld,%lld,%lld,%lld,%lld,%u\n",
                    frequency, p.pts, p.lastEmpty, p.pull, p.copied, p.returned, p.bytes);
            }
            fclose(packetFile);
        }
    }
};
} // namespace
