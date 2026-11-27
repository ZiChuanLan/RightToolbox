#include <windows.h>
#include <shobjidl.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <atomic>
#include <string>
#include <vector>
#include <new>
#include <stdexcept>

static std::atomic<long> objects{0};
static std::atomic<long> locks{0};

static std::wstring ReadString(HKEY key, const wchar_t* name) {
    DWORD size = 0;
    if (RegGetValueW(key, nullptr, name, RRF_RT_REG_SZ, nullptr, nullptr, &size) != ERROR_SUCCESS || size > 65536) return {};
    std::vector<wchar_t> buffer(size / sizeof(wchar_t) + 1);
    if (RegGetValueW(key, nullptr, name, RRF_RT_REG_SZ, nullptr, buffer.data(), &size) != ERROR_SUCCESS) return {};
    return buffer.data();
}

static DWORD ReadNumber(HKEY key, const wchar_t* name, DWORD fallback) {
    DWORD value = fallback, size = sizeof(value);
    RegGetValueW(key, nullptr, name, RRF_RT_REG_DWORD, nullptr, &value, &size);
    return value;
}

static std::vector<std::wstring> ReadMultiString(HKEY key, const wchar_t* name) {
    DWORD size = 0;
    if (RegGetValueW(key, nullptr, name, RRF_RT_REG_MULTI_SZ, nullptr, nullptr, &size) != ERROR_SUCCESS || size == 0 || size > 1048576) return {};
    std::vector<wchar_t> buffer(size / sizeof(wchar_t) + 2, L'\0');
    if (RegGetValueW(key, nullptr, name, RRF_RT_REG_MULTI_SZ, nullptr, buffer.data(), &size) != ERROR_SUCCESS) return {};
    std::vector<std::wstring> items;
    const wchar_t* cursor = buffer.data();
    while (*cursor) {
        std::wstring entry(cursor);
        cursor += entry.size() + 1;
        if (!entry.empty()) items.push_back(std::move(entry));
    }
    return items;
}

enum CommandNodeFlags : DWORD {
    NodeLeaf = 0,
    NodeSubmenu = 1,
    NodeSeparator = 2
};

struct Descriptor {
    GUID id{};
    std::wstring title, command, host, requests, icon, kind, extensions;
    DWORD minimum = 1, maximum = 10000;
    DWORD flags = NodeLeaf;
    bool isRoot = false;
    bool requireSpecialized = false;
    std::vector<std::wstring> subItems;
};

static bool LoadDescriptor(REFCLSID clsid, Descriptor& result) {
    wchar_t id[40]{};
    StringFromGUID2(clsid, id, 40);
    const std::wstring path = std::wstring(L"Software\\Classes\\CLSID\\") + id + L"\\RightToolbox";
    HKEY key = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, path.c_str(), 0, KEY_READ, &key) != ERROR_SUCCESS) return false;
    const bool owned = ReadString(key, L"Owner") == L"RightToolbox/v1";
    if (owned) {
        result.id = clsid;
        result.title = ReadString(key, L"Title");
        result.command = ReadString(key, L"CommandId");
        result.host = ReadString(key, L"HostPath");
        result.requests = ReadString(key, L"RequestDirectory");
        result.icon = ReadString(key, L"Icon");
        result.kind = ReadString(key, L"SelectionKind");
        result.extensions = ReadString(key, L"Extensions");
        result.minimum = ReadNumber(key, L"Minimum", 1);
        result.maximum = ReadNumber(key, L"Maximum", 10000);
        result.flags = ReadNumber(key, L"Flags", NodeLeaf);
        result.isRoot = ReadNumber(key, L"IsRoot", 0) != 0;
        result.requireSpecialized = ReadNumber(key, L"RequireSpecialized", 0) != 0;
        result.subItems = ReadMultiString(key, L"SubItems");
    }
    RegCloseKey(key);
    if (!owned) return false;
    if (result.flags == NodeSeparator) return true;
    if (result.flags == NodeSubmenu) return !result.title.empty();
    return !result.title.empty() && !result.command.empty() && !result.host.empty() && !result.requests.empty();
}

static bool LoadDescriptorByString(const std::wstring& clsidText, Descriptor& result) {
    GUID clsid{};
    if (FAILED(CLSIDFromString(clsidText.c_str(), &clsid))) return false;
    return LoadDescriptor(clsid, result);
}

static HRESULT CopyString(const std::wstring& text, PWSTR* output) noexcept {
    if (!output) return E_POINTER;
    *output = static_cast<PWSTR>(CoTaskMemAlloc((text.size() + 1) * sizeof(wchar_t)));
    if (!*output) return E_OUTOFMEMORY;
    memcpy(*output, text.c_str(), (text.size() + 1) * sizeof(wchar_t));
    return S_OK;
}

static std::string Utf8(const std::wstring& text) {
    if (text.empty()) return {};
    const int count = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    if (!count) throw std::runtime_error("invalid UTF-16");
    std::string output(count, '\0');
    WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), output.data(), count, nullptr, nullptr);
    return output;
}

static std::string JsonString(const std::wstring& text) {
    const auto input = Utf8(text);
    std::string output = "\"";
    const char hex[] = "0123456789abcdef";
    for (unsigned char c : input) {
        if (c == '\\' || c == '"') { output += '\\'; output += static_cast<char>(c); }
        else if (c < 32) { output += "\\u00"; output += hex[c >> 4]; output += hex[c & 15]; }
        else output += static_cast<char>(c);
    }
    return output + "\"";
}

struct SelectionEntry {
    bool isFolder = false;
    bool isFileSystem = false;
    std::wstring extension;
};

static bool CollectSelection(IShellItemArray* items, BOOL slow, std::vector<SelectionEntry>& entries, DWORD& outCount, HRESULT& outPending) {
    outPending = S_OK;
    outCount = 0;
    if (!items || FAILED(items->GetCount(&outCount)) || outCount == 0) return false;
    if (outCount > 64 && !slow) { outPending = E_PENDING; return false; }
    entries.reserve(outCount);
    for (DWORD index = 0; index < outCount; ++index) {
        IShellItem* item = nullptr;
        if (FAILED(items->GetItemAt(index, &item))) return false;
        SFGAOF attributes = 0;
        const auto hr = item->GetAttributes(SFGAO_FOLDER | SFGAO_STREAM | SFGAO_FILESYSTEM, &attributes);
        PWSTR path = nullptr;
        const auto pathResult = item->GetDisplayName(SIGDN_FILESYSPATH, &path);
        item->Release();
        if (FAILED(hr) || FAILED(pathResult) || !path) {
            CoTaskMemFree(path);
            return false;
        }
        SelectionEntry entry;
        // Shell extensions like zipfldr set both SFGAO_FOLDER and SFGAO_STREAM on .zip files; true folders lack SFGAO_STREAM.
        entry.isFolder = (attributes & (SFGAO_FOLDER | SFGAO_STREAM)) == SFGAO_FOLDER;
        entry.isFileSystem = (attributes & SFGAO_FILESYSTEM) != 0;
        std::wstring ext = PathFindExtensionW(path);
        if (!ext.empty()) CharLowerBuffW(ext.data(), static_cast<DWORD>(ext.size()));
        entry.extension = std::move(ext);
        CoTaskMemFree(path);
        entries.push_back(std::move(entry));
    }
    return true;
}

static bool MatchesEntries(const Descriptor& desc, const std::vector<SelectionEntry>& entries, DWORD count) {
    if (count < desc.minimum || count > desc.maximum) return false;
    for (const auto& entry : entries) {
        if (!entry.isFileSystem) return false;
        if (desc.kind == L"files" && entry.isFolder) return false;
        if (desc.kind == L"folders" && !entry.isFolder) return false;
        if (!desc.extensions.empty()) {
            if (entry.isFolder || entry.extension.empty()) return false;
            if (desc.extensions.find(L";" + entry.extension + L";") == std::wstring::npos) return false;
        }
    }
    return true;
}

class Command;

class CommandEnumerator final : public IEnumExplorerCommand {
    std::atomic<ULONG> refs{1};
    std::vector<IExplorerCommand*> items;
    size_t cursor = 0;
public:
    explicit CommandEnumerator(std::vector<IExplorerCommand*> list, size_t start = 0)
        : items(std::move(list)), cursor(start) {
        ++objects;
        for (auto* item : items) { if (item) item->AddRef(); }
    }
    ~CommandEnumerator() {
        for (auto* item : items) { if (item) item->Release(); }
        --objects;
    }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** output) override {
        if (!output) return E_POINTER;
        *output = nullptr;
        if (IsEqualIID(iid, IID_IUnknown) || IsEqualIID(iid, IID_IEnumExplorerCommand)) {
            *output = static_cast<IEnumExplorerCommand*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override {
        const auto left = --refs;
        if (!left) delete this;
        return left;
    }
    HRESULT STDMETHODCALLTYPE Next(ULONG celt, IExplorerCommand** pUICommand, ULONG* pceltFetched) override {
        if (!pUICommand) return E_POINTER;
        if (celt > 1 && !pceltFetched) return E_INVALIDARG;
        ULONG fetched = 0;
        while (fetched < celt && cursor < items.size()) {
            pUICommand[fetched] = items[cursor];
            if (pUICommand[fetched]) pUICommand[fetched]->AddRef();
            ++cursor;
            ++fetched;
        }
        if (pceltFetched) *pceltFetched = fetched;
        return fetched == celt ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Skip(ULONG celt) override {
        const size_t remain = items.size() - cursor;
        if (celt <= remain) { cursor += celt; return S_OK; }
        cursor = items.size();
        return S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE Reset() override {
        cursor = 0;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Clone(IEnumExplorerCommand** ppenum) override {
        if (!ppenum) return E_POINTER;
        *ppenum = nullptr;
        try {
            *ppenum = new CommandEnumerator(items, cursor);
            return S_OK;
        } catch (...) {
            return E_OUTOFMEMORY;
        }
    }
};

class Command final : public IExplorerCommand {
    std::atomic<ULONG> refs{1};
    Descriptor descriptor;
public:
    explicit Command(Descriptor value) : descriptor(std::move(value)) { ++objects; }
    ~Command() { --objects; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** output) override {
        if (!output) return E_POINTER;
        *output = nullptr;
        if (IsEqualIID(iid, IID_IUnknown) || IsEqualIID(iid, IID_IExplorerCommand)) {
            *output = static_cast<IExplorerCommand*>(this); AddRef(); return S_OK;
        }
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override { const auto left = --refs; if (!left) delete this; return left; }

    HRESULT STDMETHODCALLTYPE GetTitle(IShellItemArray*, PWSTR* output) override {
        if (!output) return E_POINTER;
        if (descriptor.flags == NodeSeparator) { *output = nullptr; return E_NOTIMPL; }
        return CopyString(descriptor.title, output);
    }

    HRESULT STDMETHODCALLTYPE GetIcon(IShellItemArray*, PWSTR* output) override {
        if (!output) return E_POINTER;
        if (descriptor.flags == NodeSeparator) { *output = nullptr; return E_NOTIMPL; }
        const auto& iconRef = descriptor.icon.empty() ? descriptor.host : descriptor.icon;
        if (iconRef.empty()) { *output = nullptr; return E_NOTIMPL; }
        return CopyString(iconRef, output);
    }

    HRESULT STDMETHODCALLTYPE GetToolTip(IShellItemArray*, PWSTR* output) override {
        if (!output) return E_POINTER;
        if (descriptor.flags == NodeSeparator) { *output = nullptr; return E_NOTIMPL; }
        return CopyString(descriptor.title, output);
    }

    HRESULT STDMETHODCALLTYPE GetCanonicalName(GUID* output) override {
        if (!output) return E_POINTER;
        *output = descriptor.id;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetFlags(EXPCMDFLAGS* output) override {
        if (!output) return E_POINTER;
        if (descriptor.flags == NodeSeparator) *output = ECF_ISSEPARATOR;
        else if (descriptor.flags == NodeSubmenu) *output = ECF_HASSUBCOMMANDS;
        else *output = ECF_DEFAULT;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE EnumSubCommands(IEnumExplorerCommand** output) override {
        if (!output) return E_POINTER;
        *output = nullptr;
        if (descriptor.flags != NodeSubmenu) return E_NOTIMPL;
        try {
            std::vector<IExplorerCommand*> children;
            children.reserve(descriptor.subItems.size());
            for (const auto& subId : descriptor.subItems) {
                Descriptor child;
                if (LoadDescriptorByString(subId, child)) {
                    children.push_back(new Command(std::move(child)));
                }
            }
            auto* enumerator = new CommandEnumerator(children, 0);
            for (auto* c : children) c->Release();
            *output = enumerator;
            return S_OK;
        } catch (...) {
            return E_FAIL;
        }
    }

    HRESULT STDMETHODCALLTYPE GetState(IShellItemArray* items, BOOL slow, EXPCMDSTATE* state) override {
        if (!state) return E_POINTER;
        *state = ECS_HIDDEN;
        try {
            if (descriptor.flags == NodeSubmenu && descriptor.isRoot) {
                DWORD count = 0;
                if (!items || FAILED(items->GetCount(&count)) || count == 0) return S_OK;
                *state = ECS_ENABLED;
                return S_OK;
            }

            std::vector<SelectionEntry> entries;
            DWORD count = 0;
            HRESULT pending = S_OK;
            if (!CollectSelection(items, slow, entries, count, pending)) {
                return pending == E_PENDING ? E_PENDING : S_OK;
            }

            if (descriptor.flags == NodeSeparator) {
                if (!descriptor.requireSpecialized) {
                    *state = ECS_ENABLED;
                    return S_OK;
                }
                for (const auto& subId : descriptor.subItems) {
                    Descriptor child;
                    if (LoadDescriptorByString(subId, child) && child.flags == NodeLeaf && MatchesEntries(child, entries, count)) {
                        *state = ECS_ENABLED;
                        return S_OK;
                    }
                }
                return S_OK;
            }

            if (descriptor.flags == NodeSubmenu) {
                for (const auto& subId : descriptor.subItems) {
                    Descriptor child;
                    if (LoadDescriptorByString(subId, child) && child.flags == NodeLeaf && MatchesEntries(child, entries, count)) {
                        *state = ECS_ENABLED;
                        return S_OK;
                    }
                }
                return S_OK;
            }

            if (MatchesEntries(descriptor, entries, count)) {
                *state = ECS_ENABLED;
            }
            return S_OK;
        } catch (...) {
            return E_FAIL;
        }
    }

    HRESULT STDMETHODCALLTYPE Invoke(IShellItemArray* items, IBindCtx*) override {
        if (descriptor.flags != NodeLeaf) return E_NOTIMPL;
        std::wstring requestPath;
        try {
            DWORD count = 0;
            if (!items || FAILED(items->GetCount(&count)) || count > 10000 || count < descriptor.minimum || count > descriptor.maximum) return E_INVALIDARG;
            GUID requestId{};
            if (FAILED(CoCreateGuid(&requestId))) return E_FAIL;
            wchar_t id[40]{}; StringFromGUID2(requestId, id, 40);
            std::wstring compact;
            for (const auto c : std::wstring(id)) if (c != L'{' && c != L'}' && c != L'-') compact += c;
            std::string json = "{\"protocolVersion\":1,\"requestId\":" + JsonString(compact) +
                ",\"commandId\":" + JsonString(descriptor.command) + ",\"phase\":\"open\",\"paths\":[";
            for (DWORD index = 0; index < count; ++index) {
                IShellItem* item = nullptr;
                if (FAILED(items->GetItemAt(index, &item))) return E_FAIL;
                PWSTR path = nullptr;
                const auto hr = item->GetDisplayName(SIGDN_FILESYSPATH, &path);
                item->Release();
                if (FAILED(hr) || !path) { CoTaskMemFree(path); return E_FAIL; }
                const auto encoded = JsonString(path);
                CoTaskMemFree(path);
                if (index) json += ',';
                json += encoded;
                if (json.size() > 2 * 1024 * 1024 - 32) return HRESULT_FROM_WIN32(ERROR_BUFFER_OVERFLOW);
            }
            json += "]}";
            if (!CreateDirectoryW(descriptor.requests.c_str(), nullptr) && GetLastError() != ERROR_ALREADY_EXISTS) return HRESULT_FROM_WIN32(GetLastError());
            requestPath = descriptor.requests + L"\\" + compact + L".json";
            HANDLE file = CreateFileW(requestPath.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (file == INVALID_HANDLE_VALUE) return HRESULT_FROM_WIN32(GetLastError());
            DWORD written = 0;
            const bool ok = WriteFile(file, json.data(), static_cast<DWORD>(json.size()), &written, nullptr) && written == json.size();
            CloseHandle(file);
            if (!ok) { DeleteFileW(requestPath.c_str()); return E_FAIL; }
            const std::wstring arguments = L"--shell-request \"" + requestPath + L"\"";
            const auto result = reinterpret_cast<INT_PTR>(ShellExecuteW(nullptr, L"open", descriptor.host.c_str(), arguments.c_str(), nullptr, SW_SHOWNORMAL));
            if (result <= 32) { DeleteFileW(requestPath.c_str()); return E_FAIL; }
            return S_OK;
        } catch (...) { if (!requestPath.empty()) DeleteFileW(requestPath.c_str()); return E_FAIL; }
    }
};

class Factory final : public IClassFactory {
    std::atomic<ULONG> refs{1};
    Descriptor descriptor;
public:
    explicit Factory(Descriptor value) : descriptor(std::move(value)) { ++objects; }
    ~Factory() { --objects; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** output) override {
        if (!output) return E_POINTER;
        *output = nullptr;
        if (IsEqualIID(iid, IID_IUnknown) || IsEqualIID(iid, IID_IClassFactory)) { *output = static_cast<IClassFactory*>(this); AddRef(); return S_OK; }
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override { const auto left = --refs; if (!left) delete this; return left; }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** output) override {
        if (outer) return CLASS_E_NOAGGREGATION;
        try {
            auto* command = new Command(descriptor);
            const auto hr = command->QueryInterface(iid, output);
            command->Release(); return hr;
        } catch (...) { return E_OUTOFMEMORY; }
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override { if (lock) ++locks; else --locks; return S_OK; }
};

// MSVC 的 combaseapi.h 已经声明了这两个导出函数（WINOLEAPI = extern "C" HRESULT __stdcall），
// 再写 __declspec(dllexport) 会触发 C2375（redefinition; different linkage）。
// MSVC 下这里只定义，导出交给链接器的 /EXPORT；MinGW 的头不声明它们，保持原有写法。
#if defined(_MSC_VER)
STDAPI DllGetClassObject(REFCLSID clsid, REFIID iid, void** output) {
#else
extern "C" __declspec(dllexport) HRESULT __stdcall DllGetClassObject(REFCLSID clsid, REFIID iid, void** output) {
#endif
    if (!output) return E_POINTER;
    *output = nullptr;
    try {
        Descriptor descriptor;
        if (!LoadDescriptor(clsid, descriptor)) return CLASS_E_CLASSNOTAVAILABLE;
        auto* factory = new Factory(std::move(descriptor));
        const auto hr = factory->QueryInterface(iid, output);
        factory->Release(); return hr;
    } catch (...) { return E_FAIL; }
}

#if defined(_MSC_VER)
STDAPI DllCanUnloadNow() {
#else
extern "C" __declspec(dllexport) HRESULT __stdcall DllCanUnloadNow() {
#endif
    return objects == 0 && locks == 0 ? S_OK : S_FALSE;
}
