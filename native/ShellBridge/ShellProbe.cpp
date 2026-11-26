#include <windows.h>
#include <shobjidl.h>
#include <shlobj.h>
#include <iostream>
#include <string>
#include <vector>

using GetFactory = HRESULT (__stdcall *)(REFCLSID, REFIID, void**);

static std::string ToUtf8(const wchar_t* text) {
    if (!text || !*text) return {};
    const int n = WideCharToMultiByte(CP_UTF8, 0, text, -1, nullptr, 0, nullptr, nullptr);
    if (n <= 1) return {};
    std::string out(static_cast<size_t>(n - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text, -1, out.data(), n - 1, nullptr, nullptr);
    return out;
}

static void PrintCommandTree(IExplorerCommand* cmd, IShellItemArray* items, int depth) {
    EXPCMDFLAGS flags = ECF_DEFAULT;
    cmd->GetFlags(&flags);
    EXPCMDSTATE state = ECS_HIDDEN;
    HRESULT stateHr = cmd->GetState(items, TRUE, &state);
    if (FAILED(stateHr) || state != ECS_ENABLED) return;

    std::string indent(static_cast<size_t>(depth * 2), ' ');
    if (flags & ECF_ISSEPARATOR) {
        std::cout << indent << "---\n";
        return;
    }

    PWSTR title = nullptr;
    PWSTR icon = nullptr;
    cmd->GetTitle(items, &title);
    cmd->GetIcon(items, &icon);
    std::cout << indent << (title ? ToUtf8(title) : "(null)") << " | icon=" << (icon ? ToUtf8(icon) : "") << "\n";
    CoTaskMemFree(title);
    CoTaskMemFree(icon);

    if (flags & ECF_HASSUBCOMMANDS) {
        IEnumExplorerCommand* enumCmds = nullptr;
        if (SUCCEEDED(cmd->EnumSubCommands(&enumCmds)) && enumCmds) {
            IExplorerCommand* child = nullptr;
            ULONG fetched = 0;
            while (enumCmds->Next(1, &child, &fetched) == S_OK && fetched == 1) {
                PrintCommandTree(child, items, depth + 1);
                child->Release();
            }
            enumCmds->Release();
        }
    }
}

int wmain(int argc, wchar_t** argv) {
    if (argc < 5) { std::cerr << "Usage: ShellProbe dll clsid --state|--invoke|--enum file...\n"; return 2; }
    if (FAILED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED))) return 3;
    HMODULE module = LoadLibraryW(argv[1]);
    if (!module) { std::cerr << "LoadLibrary: " << GetLastError() << '\n'; return 4; }
    const auto symbol = GetProcAddress(module, "DllGetClassObject");
    GetFactory factoryFunction = nullptr;
    static_assert(sizeof(factoryFunction) == sizeof(symbol));
    memcpy(&factoryFunction, &symbol, sizeof(factoryFunction));
    GUID clsid{};
    if (!factoryFunction || FAILED(CLSIDFromString(argv[2], &clsid))) return 5;
    IClassFactory* factory = nullptr;
    HRESULT hr = factoryFunction(clsid, IID_IClassFactory, reinterpret_cast<void**>(&factory));
    if (FAILED(hr)) { std::cerr << "Factory: " << std::hex << hr << '\n'; return 6; }
    IExplorerCommand* command = nullptr;
    hr = factory->CreateInstance(nullptr, IID_IExplorerCommand, reinterpret_cast<void**>(&command));
    factory->Release();
    if (FAILED(hr)) return 7;
    std::vector<PIDLIST_ABSOLUTE> ids;
    for (int index = 4; index < argc; ++index) {
        PIDLIST_ABSOLUTE id = nullptr;
        if (FAILED(SHParseDisplayName(argv[index], nullptr, &id, 0, nullptr))) return 8;
        ids.push_back(id);
    }
    IShellItemArray* items = nullptr;
    hr = SHCreateShellItemArrayFromIDLists(static_cast<UINT>(ids.size()), const_cast<PCIDLIST_ABSOLUTE*>(ids.data()), &items);
    for (auto id : ids) CoTaskMemFree(id);
    if (FAILED(hr)) return 9;
    EXPCMDSTATE state = ECS_HIDDEN;
    hr = command->GetState(items, TRUE, &state);
    std::cout << "state=" << state << " hresult=" << std::hex << hr << '\n';
    if (wcscmp(argv[3], L"--enum") == 0) {
        PrintCommandTree(command, items, 0);
    } else if (wcscmp(argv[3], L"--invoke") == 0 && state == ECS_ENABLED) {
        hr = command->Invoke(items, nullptr);
        std::cout << "invoke=" << std::hex << hr << '\n';
    }
    items->Release(); command->Release(); FreeLibrary(module); CoUninitialize();
    return FAILED(hr) ? 10 : 0;
}
