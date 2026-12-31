/*
 * Copyright (c) 2023, Nguyen Duy <wuuyi123@gmail.com> All rights reserved.
 * GitHub repo: https://github.com/nomi-san/parsec-vdd/
 *
 * Redistribution and use in source and binary forms, with or without
 * modification, are permitted provided that the following conditions are met:
 *
 *   * Redistributions of source code must retain the above copyright notice,
 *     this list of conditions and the following disclaimer.
 *   * Redistributions in binary form must reproduce the above copyright
 *     notice, this list of conditions and the following disclaimer in the
 *     documentation and/or other materials provided with the distribution.
 *
 * THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
 * AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
 * IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
 * ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE
 * LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR
 * CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF
 * SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS
 * INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN
 * CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE)
 * ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE
 * POSSIBILITY OF SUCH DAMAGE.
 *
 */

// Parsec driver interface constants from nomi-san/parsec-vdd. The driver
// is optional and must already be installed. No service or saved mode changes.
#pragma once
#include <cfgmgr32.h>
#include <thread>
#pragma comment(lib, "Cfgmgr32.lib")

namespace {
struct DisplayLayout {
    std::vector<DISPLAYCONFIG_PATH_INFO> paths;
    std::vector<DISPLAYCONFIG_MODE_INFO> modes;

    LONG Read() {
        UINT32 n = 0, m = 0;
        LONG rc = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &n, &m);
        if (rc) return rc;
        paths.resize(std::max(n, 1u));
        modes.resize(std::max(m, 1u));
        rc = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &n, paths.data(), &m, modes.data(), nullptr);
        if (rc) return rc;
        paths.resize(n);
        modes.resize(m);
        return ERROR_SUCCESS;
    }

    LONG Set(UINT32 action) {
        return SetDisplayConfig(static_cast<UINT32>(paths.size()), paths.data(),
            static_cast<UINT32>(modes.size()), modes.data(), SDC_USE_SUPPLIED_DISPLAY_CONFIG | action);
    }

    static bool TargetName(const DISPLAYCONFIG_PATH_INFO& path, DISPLAYCONFIG_TARGET_DEVICE_NAME& target) {
        target.header = {DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME, sizeof(target),
            path.targetInfo.adapterId, path.targetInfo.id};
        return DisplayConfigGetDeviceInfo(&target.header) == ERROR_SUCCESS;
    }

    static bool Parsec(const DISPLAYCONFIG_PATH_INFO& path) {
        DISPLAYCONFIG_TARGET_DEVICE_NAME target{};
        return TargetName(path, target) &&
            !_wcsnicmp(target.monitorDevicePath, L"\\\\?\\DISPLAY#PSCCDD0#", 20);
    }

    static bool DetachedParsec(const DISPLAYCONFIG_PATH_INFO& path) {
        const auto& t = path.targetInfo;
        DISPLAYCONFIG_TARGET_DEVICE_NAME target{};
        return t.outputTechnology == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_WIRED &&
            (t.statusFlags & DISPLAYCONFIG_TARGET_FORCED_AVAILABILITY_SYSTEM) &&
            TargetName(path, target) && !target.monitorDevicePath[0] && target.flags.edidIdsValid &&
            target.edidManufactureId == 0x6342 && target.edidProductCodeId == 0xCDD0; // PSCCDD0
    }
};

struct TemporaryDisplay {
    static constexpr GUID Interface{0x00b41627,0x04c4,0x429e,{0xa2,0x6e,0x02,0x65,0xcf,0x50,0xc8,0xfa}};
    static constexpr DWORD Add = 0x0022e004, Remove = 0x0022a008, Update = 0x0022a00c;
    DisplayLayout original;
    HANDLE adapter = INVALID_HANDLE_VALUE;
    DWORD index = MAXDWORD;
    std::jthread refresh;
    LUID luid{};
    UINT32 targetId{};
    bool switched = false;
    wchar_t name[CCHDEVICENAME]{};

    static bool Find(wchar_t* path, ULONG capacity) {
        return CM_Get_Device_Interface_ListW(const_cast<GUID*>(&Interface), nullptr, path, capacity,
            CM_GET_DEVICE_INTERFACE_LIST_PRESENT) == CR_SUCCESS && *path;
    }

    LONG Request(DWORD operation, DWORD& result, WORD value = 0) const {
        WORD input[16]{value};
        DWORD transferred = 0;
        if (!DeviceIoControl(adapter, operation, input, sizeof(input), &result, sizeof(result), &transferred, nullptr))
            return GetLastError();
        if (operation == Add && (transferred != sizeof(result) || result >= 8)) return ERROR_NOT_READY;
        return ERROR_SUCCESS;
    }

    bool SoleTarget() const {
        LUID current{};
        UINT32 id;
        return LanGetSoleDisplayTarget(name, &current, &id) && id == targetId &&
            current.LowPart == luid.LowPart && current.HighPart == luid.HighPart;
    }

    LONG RestoreOriginal(UINT32 action) {
        LONG rc = original.Set(action);
        // Windows can keep a disconnected monitor's desktop alive with a
        // timing it rejects on replay. Keep that same single output path
        // and let Windows resolve its mode, both at validation and restore.
        if (rc == ERROR_BAD_CONFIGURATION && original.paths.size() == 1 &&
            (original.paths.front().targetInfo.statusFlags & DISPLAYCONFIG_TARGET_FORCED_AVAILABILITY_SYSTEM))
            return original.Set(action | SDC_ALLOW_CHANGES);
        return rc;
    }

    LONG Select(const DisplayLayout& attached, DISPLAYCONFIG_PATH_INFO path) {
        const UINT s = path.sourceInfo.modeInfoIdx, t = path.targetInfo.modeInfoIdx;
        if (s >= attached.modes.size() || t >= attached.modes.size()) return ERROR_INVALID_DATA;
        DisplayLayout only;
        only.modes = {attached.modes[s], attached.modes[t]};
        if (only.modes[0].infoType != DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE ||
            only.modes[1].infoType != DISPLAYCONFIG_MODE_INFO_TYPE_TARGET) return ERROR_INVALID_DATA;
        only.modes[0].sourceMode.position = {0, 0};
        path.sourceInfo.modeInfoIdx = 0;
        path.targetInfo.modeInfoIdx = 1;
        only.paths = {path};
        luid = path.targetInfo.adapterId;
        targetId = path.targetInfo.id;
        DISPLAYCONFIG_SOURCE_DEVICE_NAME source{};
        source.header = {DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, sizeof(source), path.sourceInfo.adapterId, path.sourceInfo.id};
        LONG rc = DisplayConfigGetDeviceInfo(&source.header);
        if (rc) return rc;
        wcscpy_s(name, source.viewGdiDeviceName);
        if ((rc = only.Set(SDC_VALIDATE)) || (rc = only.Set(SDC_APPLY))) return rc;
        switched = true;
        return ERROR_SUCCESS;
    }

    LONG Configure(DWORD width, DWORD height, DWORD fps) {
        DEVMODEW best{}, mode{};
        mode.dmSize = sizeof(mode);
        for (DWORD i = 0; EnumDisplaySettingsW(name, i, &mode); ++i) {
            if (mode.dmPelsWidth == width && mode.dmPelsHeight == height && mode.dmBitsPerPel == 32 &&
                !(mode.dmDisplayFlags & DM_INTERLACED) && mode.dmDisplayFrequency >= fps &&
                mode.dmDisplayFrequency <= 240 && mode.dmDisplayFrequency > best.dmDisplayFrequency)
                best = mode;
        }
        if (!best.dmSize) return ERROR_BAD_CONFIGURATION;
        best.dmPosition = {0, 0};
        best.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL | DM_DISPLAYFREQUENCY | DM_DISPLAYFLAGS;
        if (!SoleTarget() || ChangeDisplaySettingsExW(name, &best, nullptr, CDS_TEST, nullptr) != DISP_CHANGE_SUCCESSFUL ||
            ChangeDisplaySettingsExW(name, &best, nullptr, 0, nullptr) != DISP_CHANGE_SUCCESSFUL)
            return ERROR_BAD_CONFIGURATION;
        // Driver mode changes are asynchronous. Check the actual GDI mode
        // and monitor identity before enrolling this output for capture.
        for (int attempt = 0; attempt < 40; ++attempt) {
            Sleep(50);
            if (SoleTarget() && EnumDisplaySettingsW(name, ENUM_CURRENT_SETTINGS, &mode) &&
                mode.dmPelsWidth == width && mode.dmPelsHeight == height &&
                mode.dmDisplayFrequency == best.dmDisplayFrequency && LanIsIndirectDisplay(name)) return 0;
        }
        return ERROR_NOT_READY;
    }

    LONG PrepareOriginal() {
        LONG rc = original.Read();
        if (rc || original.paths.empty()) return rc;
        for (const auto& p : original.paths)
            if (DisplayLayout::Parsec(p)) return ERROR_BUSY;
        rc = RestoreOriginal(SDC_VALIDATE);
        // With the physical monitor off, Windows can retain the last removed
        // Parsec target as the only desktop. There is no monitor to restore.
        if (rc == ERROR_GEN_FAILURE && original.paths.size() == 1 &&
            DisplayLayout::DetachedParsec(original.paths.front())) {
            original = {};
            return ERROR_SUCCESS;
        }
        return rc;
    }

    LONG Start(DWORD width, DWORD height, DWORD fps) {
        wchar_t path[512]{};
        if (!Find(path, _countof(path))) return ERROR_DEVICE_NOT_AVAILABLE;
        LONG rc = PrepareOriginal();
        if (rc) return rc;
        adapter = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (adapter == INVALID_HANDLE_VALUE) return GetLastError();
        DWORD slot;
        if ((rc = Request(Add, slot))) return rc;
        index = slot;
        // The installed driver expires a display after missed updates. Do
        // this independently of UI messages and compositor mode changes.
        refresh = std::jthread([this](std::stop_token stop) {
            DWORD unused;
            while (!stop.stop_requested() && !Request(Update, unused)) Sleep(32);
        });
        DisplayLayout attached;
        for (int attempt = 0; attempt < 80; ++attempt) {
            Sleep(50);
            rc = attached.Read();
            if (rc == ERROR_INSUFFICIENT_BUFFER) continue;
            if (rc) return rc;
            auto found = std::find_if(attached.paths.begin(), attached.paths.end(), DisplayLayout::Parsec);
            if (found == attached.paths.end()) continue;
            if (std::count_if(attached.paths.begin(), attached.paths.end(), DisplayLayout::Parsec) != 1)
                return ERROR_BUSY;
            if ((rc = Select(attached, *found))) return rc;
            return Configure(width, height, fps);
        }
        return ERROR_TIMEOUT;
    }

    LONG Close() {
        if (adapter == INVALID_HANDLE_VALUE) return ERROR_SUCCESS;
        LONG rc = ERROR_SUCCESS;
        // Leave a layout chosen by the local user alone. A departed virtual
        // monitor also invalidates snapshots that included it, so save before Add.
        if (switched && !original.paths.empty() && SoleTarget()) rc = RestoreOriginal(SDC_APPLY);
        if (refresh.joinable()) {
            refresh.request_stop();
            refresh.join();
        }
        if (index != MAXDWORD) {
            DWORD unused;
            LONG removed = Request(Remove, unused, _byteswap_ushort(static_cast<WORD>(index)));
            if (!rc) rc = removed;
        }
        CloseHandle(adapter);
        adapter = INVALID_HANDLE_VALUE;
        return rc;
    }

    ~TemporaryDisplay() { Close(); }
};
}

extern "C" __declspec(dllexport) BOOL __cdecl LanCanCreateTemporaryDisplay() {
    wchar_t path[512]{};
    return TemporaryDisplay::Find(path, _countof(path));
}

extern "C" __declspec(dllexport) LONG __cdecl LanCreateTemporaryDisplay(
    UINT width, UINT height, UINT fps, wchar_t* name, UINT capacity, void** handle) try {
    if (!handle || !name || capacity < CCHDEVICENAME) return ERROR_INVALID_PARAMETER;
    *handle = nullptr;
    auto display = std::make_unique<TemporaryDisplay>();
    LONG rc = display->Start(width, height, fps);
    if (rc) return rc;
    wcscpy_s(name, capacity, display->name);
    *handle = display.release();
    return ERROR_SUCCESS;
} catch (const std::bad_alloc&) { return ERROR_NOT_ENOUGH_MEMORY; }
  catch (const std::system_error& e) { return e.code().value(); }

extern "C" __declspec(dllexport) LONG __cdecl LanCloseTemporaryDisplay(void* handle) {
    std::unique_ptr<TemporaryDisplay> display(static_cast<TemporaryDisplay*>(handle));
    return display ? display->Close() : ERROR_SUCCESS;
}
