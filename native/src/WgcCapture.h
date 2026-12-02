#pragma once
// Zero-Copy GPU Windows Graphics Capture (WGC) for any Win32/DX11/DX12/Vulkan/OpenGL/UWP window.
// Uses pure Windows SDK WinRT ABI + dynamic combase.dll / d3d11.dll loading (zero extra runtime DLLs!).

#include <d3d11.h>
#include <dxgi1_2.h>
#include <roapi.h>
#include <winstring.h>
#include <wrl/client.h>
#include <windows.graphics.capture.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <algorithm>
#include <cstdint>

namespace fc {

class WgcWindowCapture {
public:
    WgcWindowCapture() = default;
    ~WgcWindowCapture() { close(); }

    WgcWindowCapture(const WgcWindowCapture&) = delete;
    WgcWindowCapture& operator=(const WgcWindowCapture&) = delete;

    bool init(ID3D11Device* device, HWND hwnd) {
        close();
        if (!device || !hwnd || !IsWindow(hwnd)) return false;
        if (!loadWinRtApi()) return false;

        // Ensure WinRT is initialized on this thread (safe to call even if CoInitializeEx(MTA) was already called)
        HRESULT hrRo = fnRoInit_(RO_INIT_MULTITHREADED);
        if (SUCCEEDED(hrRo)) roInited_ = true;

        Microsoft::WRL::ComPtr<IDXGIDevice> dxgiDev;
        if (FAILED(device->QueryInterface(IID_PPV_ARGS(&dxgiDev))) || !dxgiDev) return false;

        Microsoft::WRL::ComPtr<IInspectable> d3dInsp;
        if (FAILED(fnCreateD3D11Dev_(dxgiDev.Get(), &d3dInsp)) || !d3dInsp) return false;
        if (FAILED(d3dInsp.As(&winrtDevice_)) || !winrtDevice_) return false;

        // 1. Create GraphicsCaptureItem for HWND via IGraphicsCaptureItemInterop
        HSTRING hsItem = nullptr;
        HSTRING_HEADER hdrItem{};
        const wchar_t kItemClass[] = L"Windows.Graphics.Capture.GraphicsCaptureItem";
        if (FAILED(fnWinCreateStrRef_(kItemClass, UINT32(std::size(kItemClass) - 1), &hdrItem, &hsItem))) {
            close();
            return false;
        }
        Microsoft::WRL::ComPtr<IGraphicsCaptureItemInterop> itemInterop;
        if (FAILED(fnRoGetFactory_(hsItem, __uuidof(IGraphicsCaptureItemInterop), &itemInterop)) || !itemInterop) {
            close();
            return false;
        }
        if (FAILED(itemInterop->CreateForWindow(hwnd, __uuidof(ABI::Windows::Graphics::Capture::IGraphicsCaptureItem),
                                                reinterpret_cast<void**>(item_.GetAddressOf()))) || !item_) {
            close();
            return false;
        }

        ABI::Windows::Graphics::SizeInt32 sz{};
        if (FAILED(item_->get_Size(&sz)) || sz.Width < 2 || sz.Height < 2) {
            close();
            return false;
        }
        poolSize_ = sz;

        // 2. Create Free-Threaded Direct3D11CaptureFramePool (no DispatcherQueue / message loop needed!)
        HSTRING hsPool = nullptr;
        HSTRING_HEADER hdrPool{};
        const wchar_t kPoolClass[] = L"Windows.Graphics.Capture.Direct3D11CaptureFramePool";
        if (FAILED(fnWinCreateStrRef_(kPoolClass, UINT32(std::size(kPoolClass) - 1), &hdrPool, &hsPool))) {
            close();
            return false;
        }
        Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IDirect3D11CaptureFramePoolStatics2> poolStatics2;
        if (FAILED(fnRoGetFactory_(hsPool, __uuidof(ABI::Windows::Graphics::Capture::IDirect3D11CaptureFramePoolStatics2),
                                   &poolStatics2)) || !poolStatics2) {
            close();
            return false;
        }
        if (FAILED(poolStatics2->CreateFreeThreaded(
                winrtDevice_.Get(),
                ABI::Windows::Graphics::DirectX::DirectXPixelFormat_B8G8R8A8UIntNormalized,
                2,
                poolSize_,
                &framePool_)) || !framePool_) {
            close();
            return false;
        }

        // 3. Create CaptureSession, hide yellow border on Win11+, enable cursor capture, start!
        if (FAILED(framePool_->CreateCaptureSession(item_.Get(), &session_)) || !session_) {
            close();
            return false;
        }
        {
            Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IGraphicsCaptureSession2> s2;
            if (SUCCEEDED(session_.As(&s2)) && s2) {
                s2->put_IsCursorCaptureEnabled(TRUE);
            }
            Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IGraphicsCaptureSession3> s3;
            if (SUCCEEDED(session_.As(&s3)) && s3) {
                s3->put_IsBorderRequired(FALSE);
            }
        }
        if (FAILED(session_->StartCapture())) {
            close();
            return false;
        }

        device_ = device;
        hwnd_ = hwnd;
        active_ = true;
        return true;
    }

    void setCursorEnabled(bool on) {
        if (!session_) return;
        Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IGraphicsCaptureSession2> s2;
        if (SUCCEEDED(session_.As(&s2)) && s2) {
            s2->put_IsCursorCaptureEnabled(on ? TRUE : FALSE);
        }
    }

    // Drains queued frames and returns the latest VRAM ID3D11Texture2D (zero CPU copy!).
    // Returns true if a NEW frame was acquired; sets outWidth/outHeight to exact content dimensions.
    bool acquireLatestTexture(ID3D11DeviceContext* ctx,
                              Microsoft::WRL::ComPtr<ID3D11Texture2D>& outCacheTex,
                              UINT& outContentW,
                              UINT& outContentH) {
        if (!active_ || !framePool_ || !device_ || !ctx) return false;

        Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IDirect3D11CaptureFrame> latest;
        for (int drain = 0; drain < 8; ++drain) {
            Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IDirect3D11CaptureFrame> f;
            HRESULT hr = framePool_->TryGetNextFrame(&f);
            if (FAILED(hr) || !f) break;
            if (latest) closeCom(latest.Get());
            latest = f;
        }
        if (!latest) return false;

        ABI::Windows::Graphics::SizeInt32 contentSz{};
        latest->get_ContentSize(&contentSz);

        Microsoft::WRL::ComPtr<ABI::Windows::Graphics::DirectX::Direct3D11::IDirect3DSurface> surf;
        bool copied = false;
        if (SUCCEEDED(latest->get_Surface(&surf)) && surf) {
            Microsoft::WRL::ComPtr<Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess> access;
            if (SUCCEEDED(surf.As(&access)) && access) {
                Microsoft::WRL::ComPtr<ID3D11Texture2D> srcTex;
                if (SUCCEEDED(access->GetInterface(IID_PPV_ARGS(&srcTex))) && srcTex) {
                    D3D11_TEXTURE2D_DESC td{};
                    srcTex->GetDesc(&td);
                    UINT cw = (contentSz.Width > 0) ? std::min<UINT>(UINT(contentSz.Width), td.Width) : td.Width;
                    UINT ch = (contentSz.Height > 0) ? std::min<UINT>(UINT(contentSz.Height), td.Height) : td.Height;
                    cw = std::max<UINT>(2, cw);
                    ch = std::max<UINT>(2, ch);

                    bool needAlloc = !outCacheTex;
                    if (!needAlloc) {
                        D3D11_TEXTURE2D_DESC cd{};
                        outCacheTex->GetDesc(&cd);
                        if (cd.Width != cw || cd.Height != ch || cd.Format != td.Format) needAlloc = true;
                    }
                    if (needAlloc) {
                        outCacheTex.Reset();
                        D3D11_TEXTURE2D_DESC nd{};
                        nd.Width = cw;
                        nd.Height = ch;
                        nd.MipLevels = 1;
                        nd.ArraySize = 1;
                        nd.Format = td.Format;
                        nd.SampleDesc.Count = 1;
                        nd.Usage = D3D11_USAGE_DEFAULT;
                        nd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
                        device_->CreateTexture2D(&nd, nullptr, &outCacheTex);
                    }
                    if (outCacheTex) {
                        D3D11_BOX box{ 0, 0, 0, cw, ch, 1 };
                        ctx->CopySubresourceRegion(outCacheTex.Get(), 0, 0, 0, 0, srcTex.Get(), 0, &box);
                        outContentW = cw;
                        outContentH = ch;
                        copied = true;
                    }
                }
            }
        }

        closeCom(latest.Get());
        latest.Reset();

        // Recreate frame pool if window was resized so future frames match exact new size!
        if (contentSz.Width >= 2 && contentSz.Height >= 2 &&
            (contentSz.Width != poolSize_.Width || contentSz.Height != poolSize_.Height)) {
            poolSize_ = contentSz;
            framePool_->Recreate(
                winrtDevice_.Get(),
                ABI::Windows::Graphics::DirectX::DirectXPixelFormat_B8G8R8A8UIntNormalized,
                2,
                poolSize_);
        }
        return copied;
    }

    bool isActive() const { return active_; }
    UINT width() const { return UINT(std::max<int32_t>(2, poolSize_.Width)); }
    UINT height() const { return UINT(std::max<int32_t>(2, poolSize_.Height)); }

    void close() {
        active_ = false;
        if (session_) { closeCom(session_.Get()); session_.Reset(); }
        if (framePool_) { closeCom(framePool_.Get()); framePool_.Reset(); }
        item_.Reset();
        winrtDevice_.Reset();
        device_.Reset();
        hwnd_ = nullptr;
        poolSize_ = { 0, 0 };
        if (roInited_ && fnRoUninit_) {
            fnRoUninit_();
            roInited_ = false;
        }
    }

private:
    using FnRoInitialize = HRESULT(WINAPI*)(RO_INIT_TYPE);
    using FnRoUninitialize = void(WINAPI*)();
    using FnRoGetActivationFactory = HRESULT(WINAPI*)(HSTRING, REFIID, void**);
    using FnWindowsCreateStringReference = HRESULT(WINAPI*)(PCWSTR, UINT32, HSTRING_HEADER*, HSTRING*);
    using FnCreateDirect3D11DeviceFromDXGIDevice = HRESULT(WINAPI*)(IDXGIDevice*, IInspectable**);

    static void closeCom(IUnknown* unk) {
        if (!unk) return;
        Microsoft::WRL::ComPtr<ABI::Windows::Foundation::IClosable> c;
        if (SUCCEEDED(unk->QueryInterface(IID_PPV_ARGS(&c))) && c) {
            c->Close();
        }
    }

    bool loadWinRtApi() {
        if (fnRoInit_ && fnRoGetFactory_ && fnWinCreateStrRef_ && fnCreateD3D11Dev_) return true;
        HMODULE combase = LoadLibraryW(L"combase.dll");
        HMODULE d3d11 = LoadLibraryW(L"d3d11.dll");
        if (!combase || !d3d11) return false;
        fnRoInit_ = reinterpret_cast<FnRoInitialize>(GetProcAddress(combase, "RoInitialize"));
        fnRoUninit_ = reinterpret_cast<FnRoUninitialize>(GetProcAddress(combase, "RoUninitialize"));
        fnRoGetFactory_ = reinterpret_cast<FnRoGetActivationFactory>(GetProcAddress(combase, "RoGetActivationFactory"));
        fnWinCreateStrRef_ = reinterpret_cast<FnWindowsCreateStringReference>(GetProcAddress(combase, "WindowsCreateStringReference"));
        fnCreateD3D11Dev_ = reinterpret_cast<FnCreateDirect3D11DeviceFromDXGIDevice>(GetProcAddress(d3d11, "CreateDirect3D11DeviceFromDXGIDevice"));
        return fnRoInit_ && fnRoUninit_ && fnRoGetFactory_ && fnWinCreateStrRef_ && fnCreateD3D11Dev_;
    }

    FnRoInitialize fnRoInit_ = nullptr;
    FnRoUninitialize fnRoUninit_ = nullptr;
    FnRoGetActivationFactory fnRoGetFactory_ = nullptr;
    FnWindowsCreateStringReference fnWinCreateStrRef_ = nullptr;
    FnCreateDirect3D11DeviceFromDXGIDevice fnCreateD3D11Dev_ = nullptr;

    Microsoft::WRL::ComPtr<ID3D11Device> device_;
    Microsoft::WRL::ComPtr<ABI::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice> winrtDevice_;
    Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IGraphicsCaptureItem> item_;
    Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IDirect3D11CaptureFramePool> framePool_;
    Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IGraphicsCaptureSession> session_;
    ABI::Windows::Graphics::SizeInt32 poolSize_{ 0, 0 };
    HWND hwnd_ = nullptr;
    bool roInited_ = false;
    bool active_ = false;
};

} // namespace fc
