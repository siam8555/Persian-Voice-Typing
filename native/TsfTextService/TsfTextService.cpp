#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <msctf.h>
#include <oleauto.h>
#include <atomic>
#include <algorithm>
#include <utility>
#include <cwchar>
#include <cstdio>
#include <new>
#include <string>
#include <thread>
#include <vector>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "advapi32.lib")

// Per-user TSF text service. The WPF process sends UTF-8 lines over a named pipe;
// this in-process component inserts each line into the focused TSF document context.
static const CLSID CLSID_PersianVoiceTyping =
{ 0x8d61f5a1, 0x5b72, 0x4df1, { 0x9a, 0x41, 0x72, 0x3d, 0x2c, 0x88, 0x51, 0x10 } };
static const GUID GUID_PersianVoiceTyping_Profile =
{ 0x7c4b6a2d, 0x1c92, 0x4c5d, { 0x8b, 0x63, 0x4e, 0x1a, 0x59, 0x21, 0x0d, 0x77 } };
static constexpr UINT kInsertMessage = WM_APP + 0x351;

static HINSTANCE g_instance = nullptr;
static std::atomic<long> g_objects{ 0 };
static std::atomic<long> g_locks{ 0 };

static void LogRegistrationResult(const char* stage, HRESULT hr);

enum class TsfCommandKind { Begin, Update, End };
struct TsfCommand { TsfCommandKind kind; std::wstring text; };

class InsertSession final : public ITfEditSession {
    std::atomic<ULONG> refs_{ 1 };
    std::wstring text_;
    ITfContext* context_ = nullptr;
    ITfRange** trackedRange_ = nullptr;
public:
    InsertSession(ITfContext* context, std::wstring text, ITfRange** trackedRange)
        : text_(std::move(text)), context_(context), trackedRange_(trackedRange) {
        if (context_) context_->AddRef();
        ++g_objects;
    }
    ~InsertSession() {
        if (context_) context_->Release();
        --g_objects;
    }
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (riid == IID_IUnknown || riid == IID_ITfEditSession) *ppv = static_cast<ITfEditSession*>(this);
        else return E_NOINTERFACE;
        AddRef(); return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override {
        ULONG n = --refs_; if (!n) delete this;
        return n;
    }
    STDMETHODIMP DoEditSession(TfEditCookie cookie) override {
        if (!context_ || text_.empty()) return E_INVALIDARG;

        // Replace only the text range owned by this dictation session. This lets
        // TinyASR revise its live hypothesis without appending duplicate words.
        if (trackedRange_ && *trackedRange_) {
            HRESULT replaceHr = (*trackedRange_)->SetText(cookie, TF_ST_CORRECTION,
                text_.c_str(), static_cast<LONG>(text_.size()));
            LogRegistrationResult("ITfRange::SetText live update", replaceHr);
            return replaceHr;
        }

        ITfInsertAtSelection* insert = nullptr;
        HRESULT hr = context_->QueryInterface(IID_ITfInsertAtSelection, reinterpret_cast<void**>(&insert));
        LogRegistrationResult("QueryInterface ITfInsertAtSelection", hr);
        if (SUCCEEDED(hr) && insert) {
            ITfRange* insertedRange = nullptr;
            hr = insert->InsertTextAtSelection(cookie, 0, text_.c_str(),
                static_cast<LONG>(text_.size()), &insertedRange);
            LogRegistrationResult("InsertTextAtSelection", hr);
            insert->Release();
            if (SUCCEEDED(hr) && insertedRange && trackedRange_) {
                if (*trackedRange_) (*trackedRange_)->Release();
                *trackedRange_ = insertedRange; // take ownership of returned reference
                return S_OK;
            }
            if (insertedRange) insertedRange->Release();
            if (SUCCEEDED(hr)) return S_OK;
        }

        // Compatibility fallback for text stores that do not expose
        // ITfInsertAtSelection (some Office editing surfaces).
        TF_SELECTION selection{};
        ULONG fetched = 0;
        HRESULT selectionHr = context_->GetSelection(cookie, TF_DEFAULT_SELECTION, 1, &selection, &fetched);
        LogRegistrationResult("ITfContext::GetSelection fallback", selectionHr);
        if (SUCCEEDED(selectionHr) && fetched && selection.range) {
            hr = selection.range->SetText(cookie, 0, text_.c_str(), static_cast<LONG>(text_.size()));
            LogRegistrationResult("ITfRange::SetText selection fallback", hr);
            if (SUCCEEDED(hr) && trackedRange_) {
                selection.range->AddRef();
                if (*trackedRange_) (*trackedRange_)->Release();
                *trackedRange_ = selection.range;
            }
            selection.range->Release();
            return hr;
        }
        return FAILED(hr) ? hr : selectionHr;
    }
};

class PersianTextService final : public ITfTextInputProcessor {
    std::atomic<ULONG> refs_{ 1 };
    ITfThreadMgr* threadMgr_ = nullptr;
    TfClientId clientId_ = TF_CLIENTID_NULL;
    DWORD activationThreadId_ = 0;
    HWND window_ = nullptr;
    ITfRange* trackedRange_ = nullptr;
    ITfContext* trackedContext_ = nullptr;
    std::atomic<bool> running_{ false };
    std::thread pipeThread_;

    static LRESULT CALLBACK WindowProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
        auto* self = reinterpret_cast<PersianTextService*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
        if (msg == WM_NCCREATE) {
            auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
            self = static_cast<PersianTextService*>(cs->lpCreateParams);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
        }
        if (msg == kInsertMessage && self) {
            auto* command = reinterpret_cast<TsfCommand*>(lp);
            if (command) { self->HandleCommand(*command); delete command; }
            return 0;
        }
        return DefWindowProcW(hwnd, msg, wp, lp);
    }

    void ResetTrackedRange() {
        if (trackedRange_) { trackedRange_->Release(); trackedRange_ = nullptr; }
        if (trackedContext_) { trackedContext_->Release(); trackedContext_ = nullptr; }
    }

    void HandleCommand(const TsfCommand& command) {
        if (command.kind == TsfCommandKind::Begin) {
            ResetTrackedRange();
            LogRegistrationResult("Dictation session begin", S_OK);
            return;
        }
        if (command.kind == TsfCommandKind::End) {
            ResetTrackedRange();
            LogRegistrationResult("Dictation session end", S_OK);
            return;
        }
        InsertIntoFocusedContext(command.text);
    }

    void InsertIntoFocusedContext(const std::wstring& text) {
        if (!threadMgr_ || text.empty()) return;
        ITfDocumentMgr* document = nullptr;
        HRESULT hr = threadMgr_->GetFocus(&document);
        LogRegistrationResult("ITfThreadMgr::GetFocus", hr);
        if (FAILED(hr) || !document) return;
        ITfContext* context = nullptr;
        hr = document->GetTop(&context);
        LogRegistrationResult("ITfDocumentMgr::GetTop", hr);
        if (SUCCEEDED(hr) && context) {
            if (trackedContext_ && trackedContext_ != context) {
                LogRegistrationResult("Focused TSF context changed; reset live range", S_FALSE);
                ResetTrackedRange();
            }
            InsertSession* session = new (std::nothrow) InsertSession(context, text, &trackedRange_);
            if (session) {
                HRESULT sessionResult = S_OK;
                HRESULT requestHr = context->RequestEditSession(clientId_, session,
                    TF_ES_SYNC | TF_ES_READWRITE, &sessionResult);
                LogRegistrationResult("ITfContext::RequestEditSession call", requestHr);
                LogRegistrationResult("ITfContext::RequestEditSession result", sessionResult);
                session->Release();
                if (SUCCEEDED(sessionResult) && trackedRange_ && !trackedContext_) {
                    trackedContext_ = context;
                    trackedContext_->AddRef();
                }
            }
            context->Release();
        }
        document->Release();
    }

    static std::wstring Utf8ToWide(const std::string& value) {
        if (value.empty()) return {};
        int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(),
            static_cast<int>(value.size()), nullptr, 0);
        if (count <= 0) return {};
        std::wstring result(static_cast<size_t>(count), L'\0');
        MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(),
            static_cast<int>(value.size()), result.data(), count);
        return result;
    }

    void PipeLoop() {
        wchar_t pipeName[128]{};
        swprintf_s(pipeName, L"\\\\.\\pipe\\PersianVoiceTyping-Tsf-%lu-%lu", GetCurrentProcessId(), activationThreadId_);
        while (running_) {
            if (!WaitNamedPipeW(pipeName, 1000)) { Sleep(250); continue; }
            LogRegistrationResult("TSF pipe found", S_OK);
            HANDLE pipe = CreateFileW(pipeName, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL, nullptr);
            if (pipe == INVALID_HANDLE_VALUE) { LogRegistrationResult("TSF CreateFile pipe", HRESULT_FROM_WIN32(GetLastError())); Sleep(250); continue; }
            LogRegistrationResult("TSF pipe connected", S_OK);
            const char ready[] = "READY\n";
            DWORD readyWritten = 0;
            if (!WriteFile(pipe, ready, sizeof(ready) - 1, &readyWritten, nullptr)) {
                const DWORD error = GetLastError();
                LogRegistrationResult("TSF pipe READY WriteFile failed", HRESULT_FROM_WIN32(error));
                CloseHandle(pipe);
                Sleep(250);
                continue;
            }
            else if (readyWritten != sizeof(ready) - 1) {
                LogRegistrationResult("TSF pipe READY short write", HRESULT_FROM_WIN32(ERROR_WRITE_FAULT));
                CloseHandle(pipe);
                Sleep(250);
                continue;
            }
            else
                LogRegistrationResult("TSF pipe READY handshake sent", S_OK);
            std::string pending;
            char buffer[2048];
            while (running_) {
                DWORD available = 0;
                if (!PeekNamedPipe(pipe, nullptr, 0, nullptr, &available, nullptr)) {
                    const DWORD error = GetLastError();
                    LogRegistrationResult("TSF pipe PeekNamedPipe failed", HRESULT_FROM_WIN32(error));
                    break;
                }
                if (available == 0) { Sleep(20); continue; }
                DWORD read = 0;
                if (!ReadFile(pipe, buffer, std::min<DWORD>(available, static_cast<DWORD>(sizeof(buffer))), &read, nullptr)) {
                    const DWORD error = GetLastError();
                    LogRegistrationResult("TSF pipe ReadFile failed", HRESULT_FROM_WIN32(error));
                    break;
                }
                if (read == 0) {
                    LogRegistrationResult("TSF pipe ReadFile returned zero", HRESULT_FROM_WIN32(ERROR_BROKEN_PIPE));
                    break;
                }
                pending.append(buffer, read);
                size_t newline;
                while ((newline = pending.find('\n')) != std::string::npos) {
                    std::string line = pending.substr(0, newline);
                    pending.erase(0, newline + 1);
                    if (!line.empty() && window_) {
                        auto* command = new (std::nothrow) TsfCommand{};
                        if (!command) continue;
                        if (line == "B") command->kind = TsfCommandKind::Begin;
                        else if (line == "E") command->kind = TsfCommandKind::End;
                        else if (line[0] == 'U') {
                            command->kind = TsfCommandKind::Update;
                            command->text = Utf8ToWide(line.substr(1));
                        } else { delete command; continue; }
                        LogRegistrationResult("TSF pipe command received", S_OK);
                        BOOL posted = PostMessageW(window_, kInsertMessage, 0, reinterpret_cast<LPARAM>(command));
                        LogRegistrationResult("TSF PostMessage command", posted ? S_OK : HRESULT_FROM_WIN32(GetLastError()));
                        if (!posted) delete command;
                    }
                }
            }
            LogRegistrationResult(running_ ? "TSF pipe session ended; retrying" : "TSF pipe loop stopping", S_OK);
            CloseHandle(pipe);
            Sleep(100);
        }
    }

public:
    PersianTextService() { ++g_objects; }
    ~PersianTextService() {
        running_ = false;
        if (pipeThread_.joinable()) pipeThread_.join();
        if (window_) DestroyWindow(window_);
        ResetTrackedRange();
        if (threadMgr_) threadMgr_->Release();
        --g_objects;
    }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (riid == IID_IUnknown || riid == IID_ITfTextInputProcessor)
            *ppv = static_cast<ITfTextInputProcessor*>(this);
        else return E_NOINTERFACE;
        AddRef(); return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override {
        ULONG n = --refs_; if (!n) delete this; return n;
    }

    STDMETHODIMP Activate(ITfThreadMgr* manager, TfClientId clientId) override {
        if (!manager) return E_INVALIDARG;
        threadMgr_ = manager; threadMgr_->AddRef();
        clientId_ = clientId;
        activationThreadId_ = GetCurrentThreadId();

        WNDCLASSW wc{};
        wc.lpfnWndProc = WindowProc;
        wc.hInstance = g_instance;
        wc.lpszClassName = L"PersianVoiceTypingTsfMessageWindow";
        RegisterClassW(&wc);
        window_ = CreateWindowExW(0, wc.lpszClassName, L"", 0, 0, 0, 0, 0,
            HWND_MESSAGE, nullptr, g_instance, this);
        if (!window_) return HRESULT_FROM_WIN32(GetLastError());
        LogRegistrationResult("TSF Activate created message window", S_OK);

        running_ = true;
        pipeThread_ = std::thread([this] { PipeLoop(); });
        return S_OK;
    }

    STDMETHODIMP Deactivate() override {
        LogRegistrationResult("TSF Deactivate called", S_OK);
        running_ = false;
        if (pipeThread_.joinable()) pipeThread_.join();
        if (window_) { DestroyWindow(window_); window_ = nullptr; }
        ResetTrackedRange();
        if (threadMgr_) { threadMgr_->Release(); threadMgr_ = nullptr; }
        clientId_ = TF_CLIENTID_NULL;
        activationThreadId_ = 0;
        return S_OK;
    }
};

class ClassFactory final : public IClassFactory {
    std::atomic<ULONG> refs_{ 1 };
public:
    ClassFactory() { ++g_objects; }
    ~ClassFactory() { --g_objects; }
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER; *ppv = nullptr;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) *ppv = static_cast<IClassFactory*>(this);
        else return E_NOINTERFACE;
        AddRef(); return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override { ULONG n = --refs_; if (!n) delete this; return n; }
    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override {
        if (outer) return CLASS_E_NOAGGREGATION;
        auto* service = new (std::nothrow) PersianTextService();
        if (!service) return E_OUTOFMEMORY;
        HRESULT hr = service->QueryInterface(riid, ppv); service->Release(); return hr;
    }
    STDMETHODIMP LockServer(BOOL lock) override { if (lock) ++g_locks; else --g_locks; return S_OK; }
};

class ScopedComInit {
    HRESULT result_;
    bool uninitialize_;
public:
    ScopedComInit() : result_(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED)),
        uninitialize_(SUCCEEDED(result_)) {}
    ~ScopedComInit() { if (uninitialize_) CoUninitialize(); }
    HRESULT Result() const { return result_ == RPC_E_CHANGED_MODE ? S_OK : result_; }
};

static HRESULT SetStringValue(HKEY root, const std::wstring& subkey, const wchar_t* name, const std::wstring& value) {
    HKEY key = nullptr;
    LONG rc = RegCreateKeyExW(root, subkey.c_str(), 0, nullptr, 0, KEY_SET_VALUE, nullptr, &key, nullptr);
    if (rc != ERROR_SUCCESS) return HRESULT_FROM_WIN32(rc);
    rc = RegSetValueExW(key, name, 0, REG_SZ, reinterpret_cast<const BYTE*>(value.c_str()),
        static_cast<DWORD>((value.size() + 1) * sizeof(wchar_t)));
    RegCloseKey(key);
    return HRESULT_FROM_WIN32(rc);
}

STDAPI DllCanUnloadNow() { return (g_objects == 0 && g_locks == 0) ? S_OK : S_FALSE; }

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv) {
    if (clsid != CLSID_PersianVoiceTyping) return CLASS_E_CLASSNOTAVAILABLE;
    auto* factory = new (std::nothrow) ClassFactory();
    if (!factory) return E_OUTOFMEMORY;
    HRESULT hr = factory->QueryInterface(riid, ppv); factory->Release(); return hr;
}

static void LogRegistrationResult(const char* stage, HRESULT hr) {
    wchar_t temp[MAX_PATH]{};
    if (!GetTempPathW(MAX_PATH, temp)) return;
    wchar_t path[MAX_PATH]{};
    swprintf_s(path, L"%sPersianVoiceTyping-TsfRegister-%lu.log", temp, GetCurrentProcessId());
    HANDLE file = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return;
    char line[512]{};
    SYSTEMTIME now{};
    GetLocalTime(&now);
    int length = sprintf_s(line, "[%04u-%02u-%02uT%02u:%02u:%02u.%03u] pid=%lu tid=%lu %s HRESULT=0x%08lX\r\n",
        now.wYear, now.wMonth, now.wDay, now.wHour, now.wMinute, now.wSecond, now.wMilliseconds,
        GetCurrentProcessId(), GetCurrentThreadId(), stage, static_cast<unsigned long>(hr));
    DWORD written = 0;
    if (length > 0) WriteFile(file, line, static_cast<DWORD>(length), &written, nullptr);
    CloseHandle(file);
}

STDAPI DllRegisterServer() {
    ScopedComInit com;
    HRESULT hr = com.Result();
    LogRegistrationResult("CoInitialize", hr);
    if (FAILED(hr)) return hr;

    wchar_t module[MAX_PATH]{};
    if (!GetModuleFileNameW(g_instance, module, MAX_PATH)) {
        hr = HRESULT_FROM_WIN32(GetLastError());
        LogRegistrationResult("GetModuleFileName", hr);
        return hr;
    }
    wchar_t guid[64]{};
    StringFromGUID2(CLSID_PersianVoiceTyping, guid, 64);
    std::wstring key = L"Software\\Classes\\CLSID\\" + std::wstring(guid);

    hr = SetStringValue(HKEY_LOCAL_MACHINE, key, nullptr, L"Persian Voice Typing TSF");
    LogRegistrationResult("Write CLSID description (HKLM)", hr);
    if (FAILED(hr)) return hr;
    hr = SetStringValue(HKEY_LOCAL_MACHINE, key + L"\\InprocServer32", nullptr, module);
    LogRegistrationResult("Write InprocServer32 path (HKLM)", hr);
    if (FAILED(hr)) return hr;
    hr = SetStringValue(HKEY_LOCAL_MACHINE, key + L"\\InprocServer32", L"ThreadingModel", L"Apartment");
    LogRegistrationResult("Write ThreadingModel (HKLM)", hr);
    if (FAILED(hr)) return hr;

    ITfInputProcessorProfiles* profiles = nullptr;
    hr = CoCreateInstance(CLSID_TF_InputProcessorProfiles, nullptr, CLSCTX_INPROC_SERVER,
        IID_ITfInputProcessorProfiles, reinterpret_cast<void**>(&profiles));
    LogRegistrationResult("CoCreate ITfInputProcessorProfiles", hr);
    if (FAILED(hr) || !profiles) return FAILED(hr) ? hr : E_FAIL;

    hr = profiles->Register(CLSID_PersianVoiceTyping);
    LogRegistrationResult("ITfInputProcessorProfiles::Register", hr);
    if (SUCCEEDED(hr)) {
        const wchar_t description[] = L"Persian Voice Typing";
        hr = profiles->AddLanguageProfile(CLSID_PersianVoiceTyping, 0x0429,
            GUID_PersianVoiceTyping_Profile, description,
            static_cast<ULONG>(wcslen(description)), module, static_cast<ULONG>(wcslen(module)), 0);
        LogRegistrationResult("AddLanguageProfile", hr);
        if (SUCCEEDED(hr)) {
            hr = profiles->EnableLanguageProfile(CLSID_PersianVoiceTyping, 0x0429,
                GUID_PersianVoiceTyping_Profile, TRUE);
            LogRegistrationResult("EnableLanguageProfile", hr);
        }
        // Activation requires a live TSF client thread/context. Registration runs
        // from regsvr32, so activation is performed later by the app on its UI thread.
    }
    profiles->Release();
    if (FAILED(hr)) return hr;

    ITfCategoryMgr* categories = nullptr;
    hr = CoCreateInstance(CLSID_TF_CategoryMgr, nullptr, CLSCTX_INPROC_SERVER,
        IID_ITfCategoryMgr, reinterpret_cast<void**>(&categories));
    LogRegistrationResult("CoCreate ITfCategoryMgr", hr);
    if (FAILED(hr) || !categories) return FAILED(hr) ? hr : E_FAIL;
    hr = categories->RegisterCategory(CLSID_PersianVoiceTyping, GUID_TFCAT_TIP_KEYBOARD,
        CLSID_PersianVoiceTyping);
    LogRegistrationResult("RegisterCategory", hr);
    categories->Release();
    return hr;
}

STDAPI DllUnregisterServer() {
    ScopedComInit com;
    if (FAILED(com.Result())) return com.Result();
    wchar_t guid[64]{}; StringFromGUID2(CLSID_PersianVoiceTyping, guid, 64);
    std::wstring key = L"Software\\Classes\\CLSID\\" + std::wstring(guid);
    RegDeleteTreeW(HKEY_LOCAL_MACHINE, key.c_str());
    ITfCategoryMgr* categories = nullptr;
    if (SUCCEEDED(CoCreateInstance(CLSID_TF_CategoryMgr, nullptr, CLSCTX_INPROC_SERVER,
        IID_ITfCategoryMgr, reinterpret_cast<void**>(&categories))) && categories) {
        categories->UnregisterCategory(CLSID_PersianVoiceTyping, GUID_TFCAT_TIP_KEYBOARD,
            CLSID_PersianVoiceTyping);
        categories->Release();
    }
    ITfInputProcessorProfiles* profiles = nullptr;
    if (SUCCEEDED(CoCreateInstance(CLSID_TF_InputProcessorProfiles, nullptr, CLSCTX_INPROC_SERVER,
        IID_ITfInputProcessorProfiles, reinterpret_cast<void**>(&profiles))) && profiles) {
        profiles->Unregister(CLSID_PersianVoiceTyping);
        profiles->Release();
    }
    return S_OK;
}

// Test/diagnostic entry point: activates this TIP on the calling UI thread.
extern "C" __declspec(dllexport) HRESULT WINAPI PVT_ActivateProfileForCurrentThread() {
    ScopedComInit com;
    if (FAILED(com.Result())) return com.Result();
    ITfInputProcessorProfiles* profiles = nullptr;
    HRESULT hr = CoCreateInstance(CLSID_TF_InputProcessorProfiles, nullptr, CLSCTX_INPROC_SERVER,
        IID_ITfInputProcessorProfiles, reinterpret_cast<void**>(&profiles));
    if (FAILED(hr) || !profiles) return FAILED(hr) ? hr : E_FAIL;
    hr = profiles->ActivateLanguageProfile(CLSID_PersianVoiceTyping, 0x0429,
        GUID_PersianVoiceTyping_Profile);
    profiles->Release();
    return hr;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) { g_instance = instance; DisableThreadLibraryCalls(instance); }
    return TRUE;
}
