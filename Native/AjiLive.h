#pragma once
#include "aji_live_video.h"
#include <string>

class AjiLiveModule {
    HMODULE library{};
public:
    const aji_live_video_api* api{};
    AjiLiveModule() = default;
    AjiLiveModule(const AjiLiveModule&) = delete;
    AjiLiveModule& operator=(const AjiLiveModule&) = delete;
    ~AjiLiveModule() { if (library) FreeLibrary(library); }

    HRESULT Open() {
        HMODULE self{};
        static const int anchor{};
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<const wchar_t*>(&anchor), &self)) return HRESULT_FROM_WIN32(GetLastError());
        wchar_t path[32768];
        const DWORD size = GetModuleFileNameW(self, path, ARRAYSIZE(path));
        if (!size || size >= ARRAYSIZE(path)) return HRESULT_FROM_WIN32(ERROR_BAD_PATHNAME);
        std::wstring file(path, size);
        file.resize(file.find_last_of(L'\\') + 1);
        file += L"aji-video\\aji_live_video.dll";
        library = LoadLibraryExW(file.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!library) return HRESULT_FROM_WIN32(GetLastError());
        auto get = reinterpret_cast<aji_live_get_api_fn>(GetProcAddress(library, "aji_live_get_api"));
        api = get ? get(1) : nullptr;
        return api ? S_OK : E_NOINTERFACE;
    }
};
