#pragma once
#include "CapturePacer.h"
#include "EncoderTrace.h"
#include <windows.foundation.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <algorithm>
#include <chrono>
#include <memory>
#include <mutex>
#include <utility>

namespace {
class WindowsCapture {
    using Item = winrt::Windows::Graphics::Capture::GraphicsCaptureItem;
    using Pool = winrt::Windows::Graphics::Capture::Direct3D11CaptureFramePool;
    using Session = winrt::Windows::Graphics::Capture::GraphicsCaptureSession;
public:
    using Frame = winrt::Windows::Graphics::Capture::Direct3D11CaptureFrame;
private:
    // An event can be in progress during shutdown. The delegate owns just this
    // state, never the encoder, its D3D context, or the object raising the event.
    struct Pending {
        std::mutex mutex;
        winrt::handle ready;
        Frame latest{nullptr};
        CapturePacer pacer;
        std::unique_ptr<WgcArrivalTrace> trace;
        UINT arrivals = 0;
        HRESULT status = S_OK;
    };
    std::shared_ptr<Pending> pending;
    winrt::handle releaseTimer;
    UINT deferredFps = 0;
    Frame held{nullptr}; // Consumer only, at most one extra surface for a timing check.
    Item item{nullptr};
    Pool pool{nullptr};
    Session session{nullptr};
    Pool::FrameArrived_revoker arrived;
    Item::Closed_revoker closed;

    template<class T> static void Close(const T& object) noexcept {
        if (auto closable = object.template try_as<ABI::Windows::Foundation::IClosable>())
            closable->Close();
    }
public:
    HRESULT Open(ID3D11Device* device, IDXGIOutput* output, UINT& width, UINT& height,
                 std::unique_ptr<WgcArrivalTrace> trace, UINT streamFps, bool waitForViewer) try {
        DXGI_OUTPUT_DESC desc{};
        winrt::check_hresult(output->GetDesc(&desc));
        auto factory = winrt::get_activation_factory<Item, IGraphicsCaptureItemInterop>();
        winrt::check_hresult(factory->CreateForMonitor(desc.Monitor, winrt::guid_of<Item>(), winrt::put_abi(item)));
        // During a mode switch the capture item can still report the old
        // size. Use the selected monitor's current bounds, as input does.
        // CaptureWindowsFrame checks the actual content before copying it.
        MONITORINFO monitor{sizeof(monitor)};
        if (!GetMonitorInfoW(desc.Monitor, &monitor)) return DXGI_ERROR_ACCESS_LOST;
        const auto& bounds = monitor.rcMonitor;
        const winrt::Windows::Graphics::SizeInt32 size{
            bounds.right - bounds.left, bounds.bottom - bounds.top};
        if (size.Width <= 0 || size.Height <= 0) return DXGI_ERROR_ACCESS_LOST;
        width = size.Width;
        height = size.Height;
        winrt::com_ptr<IDXGIDevice> dxgi;
        winrt::check_hresult(device->QueryInterface(IID_PPV_ARGS(dxgi.put())));
        winrt::com_ptr<IInspectable> inspectable;
        winrt::check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.get(), inspectable.put()));
        auto surfaceDevice = inspectable.as<winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice>();
        // One frame can be in the encoder's copy, one pending, and one filling.
        pool = Pool::CreateFreeThreaded(surfaceDevice,
            winrt::Windows::Graphics::DirectX::DirectXPixelFormat::B8G8R8A8UIntNormalized, 3, size);
        session = pool.CreateCaptureSession(item);
        pending = std::make_shared<Pending>();
        pending->ready.attach(CreateEventW(nullptr, FALSE, FALSE, nullptr));
        if (!pending->ready) winrt::throw_last_error();
        if (streamFps == 60 || streamFps == 120) {
            constexpr DWORD highResolution = 0x00000002;
            releaseTimer.attach(CreateWaitableTimerExW(nullptr, nullptr, highResolution,
                TIMER_MODIFY_STATE | SYNCHRONIZE));
            if (auto fast = session.try_as<winrt::Windows::Graphics::Capture::IGraphicsCaptureSession5>())
                fast.MinUpdateInterval(std::chrono::milliseconds(1));
            // H.264 also serves older viewers. Keep the existing timer
            // until a low-delay decoder accepts capture-driven delivery.
            if (waitForViewer) deferredFps = streamFps;
            else pending->pacer = CapturePacer(streamFps);
        }
        pending->trace = std::move(trace);
        closed = item.Closed(winrt::auto_revoke, [state = pending](auto const&, auto const&) {
            {
                std::lock_guard guard(state->mutex);
                state->status = DXGI_ERROR_ACCESS_LOST;
            }
            SetEvent(state->ready.get());
        });
        arrived = pool.FrameArrived(winrt::auto_revoke, [state = pending](const Pool& sender, auto const&) {
            const auto entered = state->trace ? EncoderTrace::Now() : 0;
            try {
                auto frame = sender.TryGetNextFrame();
                if (!frame) return;
                const auto source = frame.SystemRelativeTime();
                std::lock_guard guard(state->mutex);
                state->pacer.Publish(source, std::chrono::steady_clock::now(), bool(state->latest));
                std::swap(state->latest, frame);
                if (state->trace) state->trace->Publish(source.count(), entered, EncoderTrace::Now());
                ++state->arrivals;
            } catch (...) {
                const HRESULT error = winrt::to_hresult();
                std::lock_guard guard(state->mutex);
                state->status = error;
            }
            SetEvent(state->ready.get());
        });
        session.StartCapture();
        return S_OK;
    } catch (...) { return winrt::to_hresult(); }

    HRESULT Take(Frame& frame, UINT& arrivals, Frame& previous, bool& advanced, bool& checkRepeat, bool& comparePrior, UINT* id = nullptr) {
        std::lock_guard guard(pending->mutex);
        if (FAILED(pending->status)) return pending->status;
        if (pending->latest && std::chrono::steady_clock::now() < pending->pacer.ReleaseTime())
            return S_FALSE;
        frame = std::move(pending->latest);
        previous = std::move(held);
        advanced = pending->pacer.Advanced();
        if (frame) pending->pacer.Taken(std::chrono::steady_clock::now(), bool(previous));
        checkRepeat = pending->pacer.CheckRepeat();
        comparePrior = pending->pacer.ComparePrior();
        arrivals = std::exchange(pending->arrivals, 0U);
        if (frame && pending->trace) {
            const auto picked = pending->trace->Pick(EncoderTrace::Now());
            if (id) *id = picked;
        }
        return frame ? S_OK : S_FALSE;
    }

    bool RetryRepeat() {
        std::lock_guard guard(pending->mutex);
        // A newer callback may already have advanced the source clock.
        return !pending->latest && pending->pacer.RetryRepeat();
    }

    template<class CheckRepeat>
    void WaitUntil(std::chrono::steady_clock::time_point deadline, LONG64* press100ns, CheckRepeat repeated,
                   bool video, bool startPacer = true,
                   std::chrono::steady_clock::time_point earliest = std::chrono::steady_clock::time_point::min()) {
        std::unique_lock guard(pending->mutex);
        if (startPacer && deferredFps) pending->pacer = CapturePacer(std::exchange(deferredFps, 0U));
        pending->pacer.TrackVideo(video);
        while (SUCCEEDED(pending->status)) {
            // Only the consumer uses the D3D context. An unfinished copy can
            // be checked on the next arrival without polling or delaying WGC.
            if (pending->pacer.CanRecover()) {
                guard.unlock();
                const bool same = repeated();
                guard.lock();
                if (FAILED(pending->status)) break;
                if (same) pending->pacer.RecoverCadence();
            }
            const auto now = std::chrono::steady_clock::now();
            if (now >= deadline) break;
            if (press100ns && pending->latest) {
                // This pointer is pinned only for the synchronous managed call.
                // Never retain it in Pending or access it from FrameArrived.
                const auto hint = InterlockedCompareExchange64(press100ns, 0, 0);
                if (pending->pacer.AdvanceForPress(hint, now)) {
                    InterlockedCompareExchange64(press100ns, 0, hint);
                    if (now < pending->pacer.ReleaseTime()) continue;
                    break;
                }
                if (now >= pending->pacer.ReleaseTime() && pending->pacer.HoldForPress(hint, now)) {
                    // A key may reach a native control immediately or cross
                    // another compositor. Keep it eligible to advance the
                    // following slot. Both windows expire on the source clock.
                    if (hint > 0) InterlockedCompareExchange64(press100ns, 0, hint);
                    held = pending->latest;
                    continue;
                }
                if (pending->pacer.SampleFirst()) held = pending->latest;
            }
            // A press can shorten the pending deadline without consuming a slot.
            const auto wake = pending->latest ?
                std::min(deadline, std::max(earliest, pending->pacer.ReleaseTime())) : deadline;
            if (now >= wake) break;
            // The last update of a burst has no newer callback to wake us.
            // A normal timed wait can oversleep its release by a whole tick.
            // Race the slot timer against replacement, keeping idle waits coarse.
            const HANDLE handles[] = {pending->ready.get(), releaseTimer.get()};
            const auto delay = wake - now;
            DWORD count = 1;
            // A wheel wait is only one frame even if the pool is empty.
            // A coarse timeout can otherwise consume two 120 Hz slots.
            if ((pending->latest || !startPacer) && releaseTimer) {
                LARGE_INTEGER due{};
                due.QuadPart = -std::chrono::ceil<winrt::clock::duration>(delay).count();
                if (SetWaitableTimer(releaseTimer.get(), &due, 0, nullptr, nullptr, FALSE))
                    count = 2;
            }
            const auto timeout = std::chrono::ceil<std::chrono::milliseconds>(delay).count();
            guard.unlock();
            const auto result = WaitForMultipleObjects(count, handles, FALSE, static_cast<DWORD>(timeout));
            const auto error = result == WAIT_FAILED ? HRESULT_FROM_WIN32(GetLastError()) : S_OK;
            guard.lock();
            if (FAILED(error)) pending->status = error;
        }
    }

    HRESULT CaptureCursor(bool enabled) try {
        auto cursor = session.try_as<winrt::Windows::Graphics::Capture::IGraphicsCaptureSession2>();
        if (!cursor) return S_FALSE;
        cursor.IsCursorCaptureEnabled(enabled);
        return S_OK;
    } catch (...) { return winrt::to_hresult(); }

    // Only the consumer can remove a pending capture. Check the item before
    // confirming silence and recheck the slot if WGC sent a possible repeat.
    template<class Matches>
    bool Unchanged(UINT width, UINT height, Matches matches) try {
        const auto size = item.Size();
        if (size.Width != static_cast<int>(width) || size.Height != static_cast<int>(height)) return false;
        Frame candidate{nullptr};
        {
            std::lock_guard guard(pending->mutex);
            if (FAILED(pending->status)) return false;
            candidate = pending->latest;
            if (!candidate) return true;
        }
        // A repeat can arrive during the comparison. Check the replacement
        // once before falling back to sending the latest available picture.
        for (int attempt = 0; attempt < 2; ++attempt) {
            if (candidate.ContentSize() != size) return false;
            auto access = candidate.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
            winrt::com_ptr<ID3D11Texture2D> surface;
            winrt::check_hresult(access->GetInterface(__uuidof(ID3D11Texture2D), surface.put_void()));
            if (!matches(surface.get())) return false;
            std::lock_guard guard(pending->mutex);
            if (FAILED(pending->status)) return false;
            if (pending->latest != candidate) {
                candidate = pending->latest;
                continue;
            }
            pending->latest = nullptr;
            held = nullptr;
            pending->arrivals = 0;
            pending->pacer.Taken();
            return true;
        }
        return false;
    } catch (...) { return false; }

    ~WindowsCapture() {
        arrived.revoke();
        closed.revoke();
        if (session) Close(session);
        if (pool) Close(pool);
    }
};
} // namespace
