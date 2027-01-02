// AwcIdd - the AWC (AirWireConnect) UMDF2 IddCx indirect display driver.
//
// Creates one virtual monitor, 2000x1200@60 by default (the shape of a 5:3 tablet), with other
// 16:10, 5:3 and 16:9 modes in landscape and portrait so the AWC app can match whichever way the
// tablet is held. Each composed frame is copied to a CPU-readable staging texture and written as
// BGRA into the named shared memory "Global\AwcFrame", which the AWC app reads.
//
// Call order and lifetimes follow Microsoft's IddSampleDriver (Windows-driver-samples,
// video/IndirectDisplay). Targets IddCx 1.4 / UMDF 2.25, i.e. Windows 10 1903 or later.

#include "Driver.h"
#include "Edid.h"
#include <new>
#include <avrt.h>
#include <sddl.h>

static const UINT kRefreshHz = 60;

struct Mode { UINT width; UINT height; };

// The first mode is the preferred one. Together they cover the usual tablet and phone shapes: 5:3, 16:10,
// 16:9, 7:5, 3:2, 4:3, 23:16 and 20:9. AWC picks the closest one for each device. Portrait modes let the
// screen stand up without rotating the desktop, which keeps frames upright for the shared-memory reader.
// No mode may have more than kMaxPixels pixels.
static const Mode kModes[] = {
    { 2000, 1200 }, { 2560, 1600 }, { 1920, 1200 }, { 1920, 1080 },
    { 1680, 1050 }, { 1600,  960 }, { 1440,  900 }, { 1280,  800 },
    { 2560, 1440 }, { 1280,  720 }, { 2240, 1600 }, { 2160, 1440 },
    { 1920, 1280 }, { 2360, 1640 }, { 2048, 1536 }, { 1600, 1200 },
    { 1024,  768 }, { 2400, 1080 }, { 1600,  720 },
    { 1200, 2000 }, { 1600, 2560 }, { 1200, 1920 }, { 1080, 1920 },
    { 1050, 1680 }, {  960, 1600 }, {  900, 1440 }, {  800, 1280 },
    { 1440, 2560 }, {  720, 1280 }, { 1600, 2240 }, { 1440, 2160 },
    { 1280, 1920 }, { 1640, 2360 }, { 1536, 2048 }, { 1200, 1600 },
    {  768, 1024 }, { 1080, 2400 }, {  720, 1600 },
};
static const UINT kModeCount = ARRAYSIZE(kModes);
static const UINT kMaxPixels = 2560 * 1600;          // largest mode, either way round

static const wchar_t kSharedName[] = L"Global\\AwcFrame";
static const UINT32 kFrameMagic = 0x31465741; // "AWF1"
static const SIZE_T kHeaderSize = 64;

// Without an explicit DACL the section gets the driver host's default one, and the AWC app
// (running as the signed-in user) cannot open it. Full access: SYSTEM, LocalService and
// the user-mode driver SID. Read-only: administrators and users signed in at this PC.
static const wchar_t kSharedSddl[] =
    L"D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;S-1-5-84-0-0-0-0-0)(A;;GR;;;BA)(A;;GR;;;IU)";

// Fixed so Windows remembers this monitor's position and scaling across restarts.
static const GUID kMonitorContainerId =
    { 0x7c1f0b52, 0x3a64, 0x4d1e, { 0x9b, 0x27, 0x51, 0xd8, 0x0e, 0x6a, 0xc4, 0x93 } };


// Shared frame export
static HANDLE g_map = nullptr;
static BYTE* g_view = nullptr;

struct SwapChainProcessor
{
    IDDCX_SWAPCHAIN swapChain = nullptr;
    HANDLE nextSurfaceEvent = nullptr;
    HANDLE terminateEvent = nullptr;
    HANDLE thread = nullptr;
    LUID renderAdapter = {};
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11Texture2D> staging;
};
static SwapChainProcessor* g_proc = nullptr;

// ---------- Shared memory ----------

static NTSTATUS OpenSharedFrame()
{
    if (g_view) return STATUS_SUCCESS;            // adapter re-initialised, e.g. after sleep

    SECURITY_ATTRIBUTES sa = { sizeof(sa), nullptr, FALSE };
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
            kSharedSddl, SDDL_REVISION_1, &sa.lpSecurityDescriptor, nullptr))
        return STATUS_UNSUCCESSFUL;

    g_map = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0,
                               (DWORD)(kHeaderSize + (SIZE_T)kMaxPixels * 4), kSharedName);
    LocalFree(sa.lpSecurityDescriptor);
    if (!g_map) return STATUS_UNSUCCESSFUL;

    g_view = static_cast<BYTE*>(MapViewOfFile(g_map, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, 0));
    if (!g_view)
    {
        CloseHandle(g_map);
        g_map = nullptr;
        return STATUS_UNSUCCESSFUL;
    }

    *reinterpret_cast<INT32*>(g_view + 4) = (INT32)kModes[0].width;
    *reinterpret_cast<INT32*>(g_view + 8) = (INT32)kModes[0].height;
    *reinterpret_cast<INT32*>(g_view + 12) = (INT32)(kModes[0].width * 4);
    *reinterpret_cast<LONG*>(g_view + 16) = 0;
    MemoryBarrier();
    *reinterpret_cast<UINT32*>(g_view) = kFrameMagic;   // last: readers treat it as "header valid"
    return STATUS_SUCCESS;
}

static void CloseSharedFrame()
{
    if (g_view) { UnmapViewOfFile(g_view); g_view = nullptr; }
    if (g_map) { CloseHandle(g_map); g_map = nullptr; }
}

// Writes one frame. Sequence counter is odd while writing so readers can detect torn frames.
static void PublishFrame(const BYTE* src, UINT srcPitch, UINT width, UINT height)
{
    if (!g_view) return;

    if ((SIZE_T)width * height > kMaxPixels) return;   // never write past the section

    LONG* seq = reinterpret_cast<LONG*>(g_view + 16);
    InterlockedIncrement(seq);                    // odd: write in progress

    const SIZE_T dstPitch = (SIZE_T)width * 4;
    for (UINT y = 0; y < height; y++)
    {
        memcpy(g_view + kHeaderSize + (SIZE_T)y * dstPitch,
               src + (SIZE_T)y * srcPitch,
               dstPitch);
    }

    *reinterpret_cast<INT32*>(g_view + 4) = (INT32)width;
    *reinterpret_cast<INT32*>(g_view + 8) = (INT32)height;
    *reinterpret_cast<INT32*>(g_view + 12) = (INT32)dstPitch;

    InterlockedIncrement(seq);                    // even: frame stable
}

// ---------- Modes ----------

// CVT reduced-blanking style timings: 160 pixels of horizontal blanking, at least 460 us of
// vertical blanking. A virtual monitor has no real signal, but Windows wants consistent numbers.
static DISPLAYCONFIG_VIDEO_SIGNAL_INFO MakeSignalInfo(const Mode& mode, bool monitorMode)
{
    const UINT64 hTotal = mode.width + 160;
    UINT64 vTotal = (UINT64)((mode.height * 10000ULL + 9723) / 9724);   // ceil(h / 0.9724)
    if (vTotal < mode.height + 23) vTotal = mode.height + 23;

    DISPLAYCONFIG_VIDEO_SIGNAL_INFO s = {};
    s.pixelRate = hTotal * vTotal * kRefreshHz;
    s.hSyncFreq.Numerator = (UINT32)(vTotal * kRefreshHz); s.hSyncFreq.Denominator = 1;
    s.vSyncFreq.Numerator = kRefreshHz; s.vSyncFreq.Denominator = 1;
    s.activeSize.cx = mode.width;  s.activeSize.cy = mode.height;
    s.totalSize.cx = (UINT32)hTotal; s.totalSize.cy = (UINT32)vTotal;
    s.AdditionalSignalInfo.videoStandard = 255;                         // D3DKMDT_VSS_OTHER
    s.AdditionalSignalInfo.vSyncFreqDivider = monitorMode ? 0 : 1;      // must be non-zero for target modes
    s.scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;
    return s;
}

static void FillMonitorModes(IDDCX_MONITOR_MODE* modes, UINT capacity, IDDCX_MONITOR_MODE_ORIGIN origin)
{
    if (capacity < kModeCount) return;              // IddCx first asks for the count, then the modes
    for (UINT i = 0; i < kModeCount; i++)
    {
        modes[i] = {};
        modes[i].Size = sizeof(IDDCX_MONITOR_MODE);
        modes[i].Origin = origin;
        modes[i].MonitorVideoSignalInfo = MakeSignalInfo(kModes[i], true);
    }
}

static NTSTATUS GetDefaultModes(IDDCX_MONITOR, const IDARG_IN_GETDEFAULTDESCRIPTIONMODES* in,
                                IDARG_OUT_GETDEFAULTDESCRIPTIONMODES* out)
{
    out->DefaultMonitorModeBufferOutputCount = kModeCount;
    out->PreferredMonitorModeIdx = 0;
    FillMonitorModes(in->pDefaultMonitorModes, in->DefaultMonitorModeBufferInputCount, IDDCX_MONITOR_MODE_ORIGIN_DRIVER);
    return STATUS_SUCCESS;
}

static NTSTATUS ParseMonitorDescription(const IDARG_IN_PARSEMONITORDESCRIPTION* in,
                                        IDARG_OUT_PARSEMONITORDESCRIPTION* out)
{
    out->MonitorModeBufferOutputCount = kModeCount;
    out->PreferredMonitorModeIdx = 0;
    FillMonitorModes(in->pMonitorModes, in->MonitorModeBufferInputCount, IDDCX_MONITOR_MODE_ORIGIN_MONITORDESCRIPTOR);
    return STATUS_SUCCESS;
}

static NTSTATUS QueryTargetModes(IDDCX_MONITOR, const IDARG_IN_QUERYTARGETMODES* in,
                                 IDARG_OUT_QUERYTARGETMODES* out)
{
    out->TargetModeBufferOutputCount = kModeCount;
    if (in->TargetModeBufferInputCount >= kModeCount)
    {
        for (UINT i = 0; i < kModeCount; i++)
        {
            IDDCX_TARGET_MODE& t = in->pTargetModes[i];
            t = {};
            t.Size = sizeof(IDDCX_TARGET_MODE);
            t.TargetVideoSignalInfo.targetVideoSignalInfo = MakeSignalInfo(kModes[i], false);
        }
    }
    return STATUS_SUCCESS;
}

static NTSTATUS CommitModes(IDDCX_ADAPTER, const IDARG_IN_COMMITMODES*)
{
    return STATUS_SUCCESS;
}

// ---------- D3D ----------

static HRESULT CreateDeviceForLuid(LUID luid, SwapChainProcessor* proc)
{
    ComPtr<IDXGIFactory1> factory;
    HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(hr)) return hr;

    for (UINT i = 0;; i++)
    {
        ComPtr<IDXGIAdapter1> adapter;
        if (factory->EnumAdapters1(i, &adapter) == DXGI_ERROR_NOT_FOUND) break;

        DXGI_ADAPTER_DESC1 desc = {};
        adapter->GetDesc1(&desc);
        if (desc.AdapterLuid.LowPart == luid.LowPart && desc.AdapterLuid.HighPart == luid.HighPart)
        {
            D3D_FEATURE_LEVEL level = {};
            return D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
                                     D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION,
                                     &proc->device, &level, &proc->context);
        }
    }
    return E_FAIL;
}

// ---------- Frame processing thread ----------

static void ProcessFrames(SwapChainProcessor* proc)
{
    if (FAILED(CreateDeviceForLuid(proc->renderAdapter, proc)))
        return;

    ComPtr<IDXGIDevice> dxgiDevice;
    proc->device.As(&dxgiDevice);

    IDARG_IN_SWAPCHAINSETDEVICE setDevice = {};
    setDevice.pDevice = dxgiDevice.Get();
    if (FAILED(IddCxSwapChainSetDevice(proc->swapChain, &setDevice)))
        return;

    HANDLE waits[2] = { proc->terminateEvent, proc->nextSurfaceEvent };

    while (true)
    {
        IDARG_OUT_RELEASEANDACQUIREBUFFER buffer = {};
        HRESULT hr = IddCxSwapChainReleaseAndAcquireBuffer(proc->swapChain, &buffer);

        if (hr == E_PENDING)
        {
            DWORD wait = WaitForMultipleObjects(2, waits, FALSE, 16);
            if (wait == WAIT_OBJECT_0 + 1 || wait == WAIT_TIMEOUT)
                continue;
            break;                              // terminate requested, or the wait failed
        }
        if (FAILED(hr))
            break;

        // Take ownership of the acquired surface (released when this ComPtr goes out of scope).
        ComPtr<IDXGIResource> surface;
        surface.Attach(buffer.MetaData.pSurface);

        ComPtr<ID3D11Texture2D> tex;
        if (SUCCEEDED(surface.As(&tex)))
        {
            D3D11_TEXTURE2D_DESC desc = {};
            tex->GetDesc(&desc);

            if (!proc->staging || [&] {
                    D3D11_TEXTURE2D_DESC sd = {};
                    proc->staging->GetDesc(&sd);
                    return sd.Width != desc.Width || sd.Height != desc.Height;
                }())
            {
                D3D11_TEXTURE2D_DESC sd = desc;
                sd.Usage = D3D11_USAGE_STAGING;
                sd.BindFlags = 0;
                sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                sd.MiscFlags = 0;
                sd.SampleDesc.Count = 1;
                sd.SampleDesc.Quality = 0;
                proc->staging.Reset();
                proc->device->CreateTexture2D(&sd, nullptr, &proc->staging);
            }

            if (proc->staging)
            {
                proc->context->CopyResource(proc->staging.Get(), tex.Get());

                D3D11_MAPPED_SUBRESOURCE mapped = {};
                if (SUCCEEDED(proc->context->Map(proc->staging.Get(), 0, D3D11_MAP_READ, 0, &mapped)))
                {
                    PublishFrame(static_cast<const BYTE*>(mapped.pData), mapped.RowPitch,
                                 desc.Width, desc.Height);
                    proc->context->Unmap(proc->staging.Get(), 0);
                }
            }
        }

        surface.Reset();
        tex.Reset();
        if (FAILED(IddCxSwapChainFinishedProcessingFrame(proc->swapChain)))
            break;
    }
}

static DWORD WINAPI ProcessFramesThread(LPVOID param)
{
    auto* proc = static_cast<SwapChainProcessor*>(param);

    DWORD taskIndex = 0;
    HANDLE task = AvSetMmThreadCharacteristicsW(L"Distribution", &taskIndex);

    ProcessFrames(proc);

    // Deleting the swap chain is what makes Windows hand us a new one after a lost device or
    // mode change. Without this the virtual monitor freezes on its last frame.
    WdfObjectDelete(proc->swapChain);
    proc->swapChain = nullptr;

    if (task) AvRevertMmThreadCharacteristics(task);
    return 0;
}

static void StopProcessor()
{
    if (!g_proc) return;
    SetEvent(g_proc->terminateEvent);
    WaitForSingleObject(g_proc->thread, INFINITE);
    CloseHandle(g_proc->thread);
    CloseHandle(g_proc->terminateEvent);
    delete g_proc;
    g_proc = nullptr;
}

static NTSTATUS MonitorAssignSwapChain(IDDCX_MONITOR, const IDARG_IN_SETSWAPCHAIN* in)
{
    StopProcessor();                              // a new swap chain replaces any previous one

    auto* proc = new (std::nothrow) SwapChainProcessor();
    if (proc)
    {
        proc->swapChain = in->hSwapChain;
        proc->nextSurfaceEvent = in->hNextSurfaceAvailable;
        proc->renderAdapter = in->RenderAdapterLuid;
        proc->terminateEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (proc->terminateEvent)
            proc->thread = CreateThread(nullptr, 0, ProcessFramesThread, proc, 0, nullptr);
        if (proc->thread)
        {
            g_proc = proc;
            return STATUS_SUCCESS;
        }
        if (proc->terminateEvent) CloseHandle(proc->terminateEvent);
        delete proc;
    }

    WdfObjectDelete(in->hSwapChain);              // tells Windows to retry with a new swap chain
    return STATUS_SUCCESS;
}

static NTSTATUS MonitorUnassignSwapChain(IDDCX_MONITOR)
{
    StopProcessor();
    return STATUS_SUCCESS;
}

// ---------- Adapter / monitor setup ----------

static NTSTATUS CreateMonitor(IDDCX_ADAPTER adapter)
{
    IDDCX_MONITOR_INFO info = {};
    info.Size = sizeof(info);
    info.MonitorType = DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HDMI;
    info.ConnectorIndex = 0;
    info.MonitorDescription.Size = sizeof(info.MonitorDescription);
    info.MonitorDescription.Type = IDDCX_MONITOR_DESCRIPTION_TYPE_EDID;
    info.MonitorDescription.DataSize = kEdidSize;
    info.MonitorDescription.pData = g_edid;
    info.MonitorContainerId = kMonitorContainerId;

    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT(&attr);

    IDARG_IN_MONITORCREATE in = {};
    in.pMonitorInfo = &info;
    in.ObjectAttributes = &attr;

    IDARG_OUT_MONITORCREATE out = {};
    NTSTATUS status = IddCxMonitorCreate(adapter, &in, &out);
    if (!NT_SUCCESS(status)) return status;

    IDARG_OUT_MONITORARRIVAL arrival = {};
    return IddCxMonitorArrival(out.MonitorObject, &arrival);
}

static NTSTATUS AdapterInitFinished(IDDCX_ADAPTER adapter, const IDARG_IN_ADAPTER_INIT_FINISHED* in)
{
    if (!NT_SUCCESS(in->AdapterInitStatus)) return in->AdapterInitStatus;
    NTSTATUS status = OpenSharedFrame();
    if (!NT_SUCCESS(status)) return status;
    return CreateMonitor(adapter);
}

// ---------- Entry points ----------

// Entering full power, the point where Microsoft's sample creates the adapter.
static NTSTATUS DeviceD0Entry(WDFDEVICE device, WDF_POWER_DEVICE_STATE previousState)
{
    IDDCX_ADAPTER_CAPS caps = {};
    caps.Size = sizeof(caps);
    caps.MaxMonitorsSupported = 1;
    caps.EndPointDiagnostics.Size = sizeof(caps.EndPointDiagnostics);
    caps.EndPointDiagnostics.GammaSupport = IDDCX_FEATURE_IMPLEMENTATION_NONE;
    caps.EndPointDiagnostics.TransmissionType = IDDCX_TRANSMISSION_TYPE_WIRED_OTHER;
    caps.EndPointDiagnostics.pEndPointFriendlyName = L"AWC Virtual Display";
    caps.EndPointDiagnostics.pEndPointManufacturerName = L"AirWireConnect";
    caps.EndPointDiagnostics.pEndPointModelName = L"AWC-IDD";

    IDDCX_ENDPOINT_VERSION version = {};
    version.Size = sizeof(version);
    version.MajorVer = 1;
    caps.EndPointDiagnostics.pFirmwareVersion = &version;    // both are required
    caps.EndPointDiagnostics.pHardwareVersion = &version;

    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT(&attr);

    IDARG_IN_ADAPTER_INIT adapterInit = {};
    adapterInit.WdfDevice = device;
    adapterInit.pCaps = &caps;
    adapterInit.ObjectAttributes = &attr;

    IDARG_OUT_ADAPTER_INIT adapterOut = {};
    NTSTATUS status = IddCxAdapterInitAsync(&adapterInit, &adapterOut);

    // Report a failed first start in Device Manager. When waking from sleep the adapter may
    // already exist, and failing here would take the whole device down.
    return previousState == WdfPowerDeviceD3Final ? status : STATUS_SUCCESS;
}

static VOID DeviceCleanup(WDFOBJECT)
{
    StopProcessor();
    CloseSharedFrame();
}

NTSTATUS AwcDeviceAdd(WDFDRIVER, PWDFDEVICE_INIT deviceInit)
{
    BuildEdid();

    WDF_PNPPOWER_EVENT_CALLBACKS power;
    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&power);
    power.EvtDeviceD0Entry = DeviceD0Entry;
    WdfDeviceInitSetPnpPowerEventCallbacks(deviceInit, &power);

    IDD_CX_CLIENT_CONFIG config;
    IDD_CX_CLIENT_CONFIG_INIT(&config);
    config.EvtIddCxAdapterInitFinished = AdapterInitFinished;
    config.EvtIddCxAdapterCommitModes = CommitModes;
    config.EvtIddCxParseMonitorDescription = ParseMonitorDescription;
    config.EvtIddCxMonitorGetDefaultDescriptionModes = GetDefaultModes;
    config.EvtIddCxMonitorQueryTargetModes = QueryTargetModes;
    config.EvtIddCxMonitorAssignSwapChain = MonitorAssignSwapChain;
    config.EvtIddCxMonitorUnassignSwapChain = MonitorUnassignSwapChain;

    NTSTATUS status = IddCxDeviceInitConfig(deviceInit, &config);
    if (!NT_SUCCESS(status)) return status;

    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT(&attr);
    attr.EvtCleanupCallback = DeviceCleanup;

    WDFDEVICE device = nullptr;
    status = WdfDeviceCreate(&deviceInit, &attr, &device);
    if (!NT_SUCCESS(status)) return status;

    return IddCxDeviceInitialize(device);
}

extern "C" NTSTATUS DriverEntry(PDRIVER_OBJECT driverObject, PUNICODE_STRING registryPath)
{
    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, AwcDeviceAdd);

    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT(&attr);

    return WdfDriverCreate(driverObject, registryPath, &attr, &config, WDF_NO_HANDLE);
}
