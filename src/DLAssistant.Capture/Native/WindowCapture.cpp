#include <Windows.h>
#include <d3d11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <memory>
#include <mutex>
#include <utility>

namespace {
using winrt::Windows::Graphics::SizeInt32;
namespace Dx = winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::Capture;
using Access = ::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess;
using Frame = Direct3D11CaptureFrame;
using Pool = Direct3D11CaptureFramePool;
using winrt::check_hresult;
using winrt::com_ptr;

constexpr HRESULT WrongSize = HRESULT_FROM_WIN32(ERROR_BAD_LENGTH);
constexpr HRESULT WindowGone = HRESULT_FROM_WIN32(ERROR_INVALID_WINDOW_HANDLE);
constexpr double MaxAgeMs = 250.0;

// Include the possible letterbox inset and both HUD scales on 16:10.
// Size the staging texture from the same bounds used during copy/readback.
struct HudBounds {
    UINT top, left, bottomStart;
    static HudBounds For(UINT w, UINT h) {
        if (w * 10 == h * 16) return {h * 3 / 10, w * 7 / 10, h * 11 / 20};
        return {h / 4, w * 3 / 4, h * 7 / 12};
    }
};

double AgeMilliseconds(int64_t systemTime) {
    static const double frequency = [] {
        LARGE_INTEGER hz;
        QueryPerformanceFrequency(&hz);
        return static_cast<double>(hz.QuadPart);
    }();
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    // WGC SystemRelativeTime is based on QPC, expressed in 100 ns units.
    return now.QuadPart * (1000.0 / frequency) - systemTime / 10000.0;
}

struct MtaLifetime {
    CO_MTA_USAGE_COOKIE cookie{};
    MtaLifetime() { check_hresult(CoIncrementMTAUsage(&cookie)); }
    ~MtaLifetime() { CoDecrementMTAUsage(cookie); }
};

// Callbacks own only the mailbox. No raw session pointer crosses to a WGC
// worker thread. The pool can continue producing frames between 5 Hz reads.
struct Latest {
    std::mutex mutex;
    Frame next{nullptr};
    int64_t newest{};
    HRESULT failure{S_OK};

    void Fail(HRESULT reason) {
        std::lock_guard guard(mutex);
        if (SUCCEEDED(failure)) failure = reason;
        next = nullptr;
    }

    void Arrived(Pool const& sender) noexcept {
        try {
            auto frame = sender.TryGetNextFrame();
            if (!frame) return;
            auto stamp = frame.SystemRelativeTime().count();
            std::lock_guard guard(mutex);
            // 只保留时间戳最新的帧。识别速度低于采集速度时，避免逐帧排队导致提醒越来越晚。
            if (stamp > newest && SUCCEEDED(failure)) {
                newest = stamp;
                next = std::move(frame);
            }
        } catch (...) {
            Fail(winrt::to_hresult());
        }
    }

    Frame Take() {
        std::lock_guard guard(mutex);
        check_hresult(failure);
        return std::exchange(next, Frame{nullptr});
    }
};

struct Capture {
    MtaLifetime mta;
    HWND hwnd{};
    DWORD pid{}, tid{};
    SizeInt32 size{};
    com_ptr<ID3D11Device> device;
    com_ptr<ID3D11DeviceContext> context;
    com_ptr<ID3D11Texture2D> staging;
    GraphicsCaptureItem item{nullptr};
    Pool pool{nullptr};
    GraphicsCaptureSession session{nullptr};
    std::shared_ptr<Latest> latest{std::make_shared<Latest>()};
    winrt::event_token arrival{}, closed{};

    ~Capture() {
        if (item && closed.value) item.Closed(closed);
        if (pool && arrival.value) pool.FrameArrived(arrival);
        latest->Fail(RO_E_CLOSED);
        try { if (session) session.Close(); } catch (...) {}
        try { if (pool) pool.Close(); } catch (...) {}
    }

    void Start(HWND target) {
        hwnd = target;
        tid = GetWindowThreadProcessId(hwnd, &pid);
        if (!tid || !IsWindowVisible(hwnd) || IsIconic(hwnd)) winrt::throw_hresult(WindowGone);
        if (!GraphicsCaptureSession::IsSupported())
            winrt::throw_hresult(HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED));
        auto interop = winrt::get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        check_hresult(interop->CreateForWindow(hwnd, winrt::guid_of<GraphicsCaptureItem>(), winrt::put_abi(item)));
        size = item.Size();
        if (!((size.Width == 1920 && (size.Height == 1080 || size.Height == 1200)) ||
              (size.Width == 2560 && (size.Height == 1440 || size.Height == 1600))))
            winrt::throw_hresult(WrongSize);
        CheckTarget();

        check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION,
            device.put(), nullptr, context.put()));
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = size.Width;
        const auto bounds = HudBounds::For(size.Width, size.Height);
        desc.Height = bounds.top + size.Height - bounds.bottomStart;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        check_hresult(device->CreateTexture2D(&desc, nullptr, staging.put()));
        com_ptr<::IInspectable> bridge;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(device.as<IDXGIDevice>().get(), bridge.put()));
        pool = Pool::CreateFreeThreaded(bridge.as<Dx::Direct3D11::IDirect3DDevice>(),
            Dx::DirectXPixelFormat::B8G8R8A8UIntNormalized, 3, size);
        session = pool.CreateCaptureSession(item);
        if (auto cursor = session.try_as<IGraphicsCaptureSession2>())
            cursor.IsCursorCaptureEnabled(false);
        if (auto cadence = session.try_as<IGraphicsCaptureSession5>())
            cadence.MinUpdateInterval(std::chrono::milliseconds(50));
        closed = item.Closed([slot = latest](auto const&, auto const&) { slot->Fail(WindowGone); });
        arrival = pool.FrameArrived([slot = latest](Pool const& sender, auto const&) {
            slot->Arrived(sender);
        });
        session.StartCapture();
    }

    void CheckTarget() const {
        DWORD currentPid{};
        if (GetWindowThreadProcessId(hwnd, &currentPid) != tid || currentPid != pid)
            winrt::throw_hresult(WindowGone);
    }

    void CopyHud(ID3D11Texture2D* source, BYTE* output) {
        // The full header includes the scoreboard test at rows 106-114 in
        // the 480-line detector. Leave a margin for the minimap resampler.
        const UINT w = size.Width, h = size.Height;
        const auto [top, x, y] = HudBounds::For(w, h);
        // 仅把顶栏和小地图沿纵向拼入可读纹理。复制到 CPU 时按真实行跨度读取，并放回原画面的对应位置。
        const D3D11_BOX header{0, 0, 0, w, top, 1};
        const D3D11_BOX minimap{x, y, 0, w, h, 1};
        context->CopySubresourceRegion(staging.get(), 0, 0, 0, 0, source, 0, &header);
        context->CopySubresourceRegion(staging.get(), 0, 0, top, 0, source, 0, &minimap);
        D3D11_MAPPED_SUBRESOURCE mapped{};
        check_hresult(context->Map(staging.get(), 0, D3D11_MAP_READ, 0, &mapped));
        const BYTE* src = static_cast<BYTE*>(mapped.pData);
        for (UINT i = 0; i < top; ++i)
            memcpy(output + i * w * 4, src + i * mapped.RowPitch, w * 4);
        for (UINT i = y; i < h; ++i)
            memcpy(output + (i * w + x) * 4, src + (top + i - y) * mapped.RowPitch, (w - x) * 4);
        context->Unmap(staging.get(), 0);
    }

    HRESULT Read(BYTE* output, int length, double& age) {
        if (length != size.Width * size.Height * 4) return E_INVALIDARG;
        CheckTarget();
        auto frame = latest->Take();
        if (!frame || IsIconic(hwnd) || !IsWindowVisible(hwnd)) return S_FALSE;
        auto current = frame.ContentSize();
        if (current.Width != size.Width || current.Height != size.Height) return WrongSize;
        auto stamp = frame.SystemRelativeTime().count();
        age = AgeMilliseconds(stamp);
        if (age < 0 || age > MaxAgeMs) return S_FALSE;
        com_ptr<ID3D11Texture2D> texture;
        check_hresult(frame.Surface().as<Access>()->GetInterface(IID_PPV_ARGS(texture.put())));
        D3D11_TEXTURE2D_DESC desc{};
        texture->GetDesc(&desc);
        if (desc.Width < static_cast<UINT>(size.Width) || desc.Height < static_cast<UINT>(size.Height) ||
            desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM) return WrongSize;
        CopyHud(texture.get(), output);
        CheckTarget();
        age = AgeMilliseconds(stamp);
        return age > MaxAgeMs ? S_FALSE : S_OK;
    }
};
}

extern "C" __declspec(dllexport) HRESULT __stdcall DlaOpen(
    HWND hwnd, Capture** handle, int* width, int* height) noexcept {
    if (!handle || !width || !height) return E_POINTER;
    *handle = nullptr;
    try {
        auto result = std::make_unique<Capture>();
        result->Start(hwnd);
        *width = result->size.Width;
        *height = result->size.Height;
        *handle = result.release();
        return S_OK;
    } catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT __stdcall DlaRead(
    Capture* handle, BYTE* pixels, int length, double* age) noexcept {
    if (!handle || !pixels || !age) return E_POINTER;
    try { return handle->Read(pixels, length, *age); }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) void __stdcall DlaClose(Capture* handle) noexcept {
    delete handle;
}
