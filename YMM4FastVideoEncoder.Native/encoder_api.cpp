#include "encoder_api.h"
#include "d3d12_h264_encoder.h"
#include "h264_headers.h"

#include <algorithm>
#include <cstring>
#include <memory>
#include <string>

namespace
{
    thread_local std::wstring g_lastError;

    void SetLastErrorText(const std::wstring& text)
    {
        g_lastError = text;
    }

    void ClearLastErrorText()
    {
        g_lastError.clear();
    }
}

extern "C" {

FVE_API int32_t FveProbeD3D12H264(
    void* d3d11Device,
    uint32_t width,
    uint32_t height,
    uint32_t fpsNum,
    uint32_t fpsDen,
    FveProbeResult* outResult)
{
    ClearLastErrorText();
    if (!outResult)
    {
        SetLastErrorText(L"outResult is null");
        return static_cast<int32_t>(E_POINTER);
    }

    std::wstring error;
    const HRESULT hr = fve::ProbeD3D12H264Support(
        static_cast<ID3D11Device*>(d3d11Device),
        width,
        height,
        fpsNum,
        fpsDen,
        *outResult,
        error);
    if (FAILED(hr))
        SetLastErrorText(error);
    return static_cast<int32_t>(hr);
}

FVE_API int32_t FveCreateD3D12H264Encoder(
    const FveEncoderConfig* config,
    void** outHandle)
{
    ClearLastErrorText();
    if (!config || !outHandle)
    {
        SetLastErrorText(L"config or outHandle is null");
        return static_cast<int32_t>(E_POINTER);
    }

    *outHandle = nullptr;
    auto encoder = std::make_unique<fve::D3D12H264Encoder>();
    std::wstring error;
    const HRESULT hr = encoder->Initialize(*config, error);
    if (FAILED(hr))
    {
        SetLastErrorText(error);
        return static_cast<int32_t>(hr);
    }

    *outHandle = encoder.release();
    return static_cast<int32_t>(S_OK);
}

FVE_API int32_t FveEncodeD3D11Texture(
    void* handle,
    void* d3d11Texture,
    int32_t reusePreviousInput)
{
    ClearLastErrorText();
    if (!handle)
    {
        SetLastErrorText(L"encoder handle is null");
        return static_cast<int32_t>(E_INVALIDARG);
    }

    auto* encoder = static_cast<fve::D3D12H264Encoder*>(handle);
    std::wstring error;
    const HRESULT hr = encoder->EncodeD3D11Texture(
        static_cast<ID3D11Texture2D*>(d3d11Texture),
        reusePreviousInput != 0,
        error);
    if (FAILED(hr))
        SetLastErrorText(error);
    return static_cast<int32_t>(hr);
}

FVE_API int32_t FveEncodeBgraBuffer(
    void* handle,
    const uint8_t* bgraData,
    uint32_t stride,
    int32_t reusePreviousInput)
{
    ClearLastErrorText();
    if (!handle)
    {
        SetLastErrorText(L"encoder handle is null");
        return static_cast<int32_t>(E_INVALIDARG);
    }

    auto* encoder = static_cast<fve::D3D12H264Encoder*>(handle);
    std::wstring error;
    const HRESULT hr = encoder->EncodeBgraBuffer(
        bgraData,
        stride,
        reusePreviousInput != 0,
        error);
    if (FAILED(hr))
        SetLastErrorText(error);
    return static_cast<int32_t>(hr);
}

FVE_API int32_t FveWriteAudioFloat(
    void* handle,
    const float* samples,
    uint32_t sampleCount)
{
    ClearLastErrorText();
    if (!handle)
    {
        SetLastErrorText(L"encoder handle is null");
        return static_cast<int32_t>(E_INVALIDARG);
    }

    auto* encoder = static_cast<fve::D3D12H264Encoder*>(handle);
    std::wstring error;
    const HRESULT hr = encoder->WriteAudioFloat(samples, sampleCount, error);
    if (FAILED(hr))
        SetLastErrorText(error);
    return static_cast<int32_t>(hr);
}

FVE_API int32_t FveFinalizeEncoder(void* handle)
{
    ClearLastErrorText();
    if (!handle)
    {
        SetLastErrorText(L"encoder handle is null");
        return static_cast<int32_t>(E_INVALIDARG);
    }

    auto* encoder = static_cast<fve::D3D12H264Encoder*>(handle);
    std::wstring error;
    const HRESULT hr = encoder->Finalize(error);
    if (FAILED(hr))
        SetLastErrorText(error);
    return static_cast<int32_t>(hr);
}

FVE_API void FveDestroyEncoder(void* handle)
{
    delete static_cast<fve::D3D12H264Encoder*>(handle);
}

FVE_API int32_t FveCreateD3D12H264PacketEncoder(
    const FveEncoderConfig* config,
    FvePacketCallback callback,
    void* userData,
    uint8_t* outSpsPps,
    uint32_t spsPpsCapacity,
    uint32_t* outSpsPpsSize,
    uint32_t* outProfileIdc,
    uint32_t* outLevelIdc,
    void** outHandle)
{
    ClearLastErrorText();
    if (!config || !callback || !outHandle)
    {
        SetLastErrorText(L"config, callback, or outHandle is null");
        return static_cast<int32_t>(E_POINTER);
    }

    *outHandle = nullptr;
    auto encoder = std::make_unique<fve::D3D12H264Encoder>();
    std::vector<uint8_t> spsPps;
    uint32_t profileIdc = 100;
    uint32_t levelIdc = 42;
    std::wstring error;
    const HRESULT hr = encoder->InitializePacketMode(*config, callback, userData, spsPps, profileIdc, levelIdc, error);
    if (FAILED(hr))
    {
        SetLastErrorText(error);
        return static_cast<int32_t>(hr);
    }

    if (outSpsPpsSize)
        *outSpsPpsSize = static_cast<uint32_t>(spsPps.size());
    if (outProfileIdc)
        *outProfileIdc = profileIdc;
    if (outLevelIdc)
        *outLevelIdc = levelIdc;
    if (outSpsPps && spsPpsCapacity > 0 && !spsPps.empty())
    {
        const size_t copyBytes = std::min<size_t>(spsPps.size(), spsPpsCapacity);
        std::memcpy(outSpsPps, spsPps.data(), copyBytes);
    }

    *outHandle = encoder.release();
    return static_cast<int32_t>(S_OK);
}

FVE_API int32_t FveBeginChunk(
    void* handle,
    uint64_t startFrameIndex,
    uint32_t idrPicId)
{
    ClearLastErrorText();
    if (!handle)
    {
        SetLastErrorText(L"encoder handle is null");
        return static_cast<int32_t>(E_INVALIDARG);
    }

    auto* encoder = static_cast<fve::D3D12H264Encoder*>(handle);
    std::wstring error;
    const HRESULT hr = encoder->BeginChunk(startFrameIndex, idrPicId, error);
    if (FAILED(hr))
        SetLastErrorText(error);
    return static_cast<int32_t>(hr);
}

FVE_API int32_t FveFlushChunk(void* handle)
{
    ClearLastErrorText();
    if (!handle)
    {
        SetLastErrorText(L"encoder handle is null");
        return static_cast<int32_t>(E_INVALIDARG);
    }

    auto* encoder = static_cast<fve::D3D12H264Encoder*>(handle);
    std::wstring error;
    const HRESULT hr = encoder->FlushChunk(error);
    if (FAILED(hr))
        SetLastErrorText(error);
    return static_cast<int32_t>(hr);
}

FVE_API int32_t FveCreateMp4Muxer(
    const FveEncoderConfig* config,
    const uint8_t* spsPps,
    uint32_t spsPpsSize,
    uint32_t profileIdc,
    uint32_t levelIdc,
    void** outMuxer)
{
    ClearLastErrorText();
    if (!config || !config->outputPath || !outMuxer)
    {
        SetLastErrorText(L"config, outputPath, or outMuxer is null");
        return static_cast<int32_t>(E_POINTER);
    }

    *outMuxer = nullptr;
    auto muxer = std::make_unique<fve::MfMuxer>();
    fve::MfMuxerConfig muxConfig{};
    muxConfig.outputPath = config->outputPath;
    muxConfig.width = config->width;
    muxConfig.height = config->height;
    muxConfig.fpsNum = config->fpsNum > 0 ? config->fpsNum : 60u;
    muxConfig.fpsDen = config->fpsDen > 0 ? config->fpsDen : 1u;
    muxConfig.videoBitrate = config->targetBitrate > 0 ? config->targetBitrate : 12000000ull;
    muxConfig.profileIdc = profileIdc;
    muxConfig.levelIdc = levelIdc;
    muxConfig.audioSampleRate = config->audioSampleRate;
    muxConfig.audioChannels = config->audioChannels;
    muxConfig.audioBitrate = config->audioBitrate;
    if (spsPps && spsPpsSize > 0)
        muxConfig.spsPpsAnnexB.assign(spsPps, spsPps + spsPpsSize);

    std::wstring error;
    const HRESULT hr = muxer->Initialize(muxConfig, error);
    if (FAILED(hr))
    {
        SetLastErrorText(error);
        return static_cast<int32_t>(hr);
    }

    *outMuxer = muxer.release();
    return static_cast<int32_t>(S_OK);
}

FVE_API int32_t FveMuxerWriteVideoPacket(
    void* muxer,
    const uint8_t* data,
    uint32_t size,
    uint64_t frameIndex,
    int32_t isIdr)
{
    ClearLastErrorText();
    if (!muxer)
    {
        SetLastErrorText(L"muxer handle is null");
        return static_cast<int32_t>(E_INVALIDARG);
    }

    auto* instance = static_cast<fve::MfMuxer*>(muxer);
    std::wstring error;
    const HRESULT hr = instance->WriteVideoFrame(data, size, frameIndex, isIdr != 0, error);
    if (FAILED(hr))
        SetLastErrorText(error);
    return static_cast<int32_t>(hr);
}

FVE_API int32_t FveMuxerWriteAudioFloat(
    void* muxer,
    const float* samples,
    uint32_t sampleCount)
{
    ClearLastErrorText();
    if (!muxer)
    {
        SetLastErrorText(L"muxer handle is null");
        return static_cast<int32_t>(E_INVALIDARG);
    }

    auto* instance = static_cast<fve::MfMuxer*>(muxer);
    std::wstring error;
    const HRESULT hr = instance->WriteAudioFloat(samples, sampleCount, error);
    if (FAILED(hr))
        SetLastErrorText(error);
    return static_cast<int32_t>(hr);
}

FVE_API int32_t FveMuxerFinalize(void* muxer)
{
    ClearLastErrorText();
    if (!muxer)
    {
        SetLastErrorText(L"muxer handle is null");
        return static_cast<int32_t>(E_INVALIDARG);
    }

    auto* instance = static_cast<fve::MfMuxer*>(muxer);
    std::wstring error;
    const HRESULT hr = instance->Finalize(error);
    if (FAILED(hr))
        SetLastErrorText(error);
    return static_cast<int32_t>(hr);
}

FVE_API void FveDestroyMp4Muxer(void* muxer)
{
    delete static_cast<fve::MfMuxer*>(muxer);
}

FVE_API uint32_t FveGetLastErrorMessage(wchar_t* buffer, uint32_t bufferChars)
{
    if (!buffer || bufferChars == 0)
        return static_cast<uint32_t>(g_lastError.size());

    const size_t copyCount = std::min<size_t>(g_lastError.size(), static_cast<size_t>(bufferChars - 1));
    if (copyCount > 0)
        std::wmemcpy(buffer, g_lastError.data(), copyCount);
    buffer[copyCount] = L'\0';
    return static_cast<uint32_t>(copyCount);
}

FVE_API uint32_t FveBuildH264Headers(
    uint32_t width,
    uint32_t height,
    uint32_t fpsNum,
    uint32_t fpsDen,
    uint32_t profileIdc,
    uint32_t levelIdc,
    int32_t cabac,
    int32_t transform8x8,
    uint32_t log2MaxFrameNumMinus4,
    uint32_t log2MaxPicOrderCntLsbMinus4,
    uint8_t* buffer,
    uint32_t bufferBytes)
{
    fve::H264HeaderParams params{};
    params.width = width;
    params.height = height;
    params.fpsNum = fpsNum;
    params.fpsDen = fpsDen;
    params.profileIdc = profileIdc;
    params.levelIdc = levelIdc;
    params.cabac = cabac != 0;
    params.transform8x8 = transform8x8 != 0;
    params.constrainedIntraPred = false;
    params.log2MaxFrameNumMinus4 = log2MaxFrameNumMinus4;
    params.log2MaxPicOrderCntLsbMinus4 = log2MaxPicOrderCntLsbMinus4;
    params.maxNumRefFrames = 1;

    const auto bytes = fve::BuildH264SpsPpsAnnexB(params);
    if (buffer && bufferBytes > 0)
    {
        const size_t toCopy = std::min<size_t>(bytes.size(), bufferBytes);
        std::memcpy(buffer, bytes.data(), toCopy);
    }
    return static_cast<uint32_t>(bytes.size());
}

}
