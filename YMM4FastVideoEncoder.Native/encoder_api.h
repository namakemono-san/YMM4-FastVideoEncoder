#pragma once

#include <cstdint>

#ifdef YMM4FVE_NATIVE_EXPORTS
#define FVE_API __declspec(dllexport)
#else
#define FVE_API __declspec(dllimport)
#endif

extern "C" {

struct FveEncoderConfig
{
    uint32_t width;
    uint32_t height;
    uint32_t fpsNum;
    uint32_t fpsDen;
    uint32_t audioSampleRate;
    uint32_t audioChannels;
    uint32_t audioBitrate;
    uint64_t targetBitrate;
    uint64_t peakBitrate;
    uint32_t gopLength;
    uint32_t qp;
    void* d3d11Device;
    const wchar_t* outputPath;
};

struct FveProbeResult
{
    int32_t supported;
    int32_t hresult;
    uint32_t validationFlags;
    uint32_t supportFlags;
    uint32_t maxDpbCapacity;
    wchar_t adapterName[128];
};

FVE_API int32_t FveProbeD3D12H264(
    void* d3d11Device,
    uint32_t width,
    uint32_t height,
    uint32_t fpsNum,
    uint32_t fpsDen,
    FveProbeResult* outResult);

FVE_API int32_t FveCreateD3D12H264Encoder(
    const FveEncoderConfig* config,
    void** outHandle);

FVE_API int32_t FveEncodeD3D11Texture(
    void* handle,
    void* d3d11Texture,
    int32_t reusePreviousInput);

FVE_API int32_t FveEncodeBgraBuffer(
    void* handle,
    const uint8_t* bgraData,
    uint32_t stride,
    int32_t reusePreviousInput);

FVE_API int32_t FveWriteAudioFloat(
    void* handle,
    const float* samples,
    uint32_t sampleCount);

FVE_API int32_t FveFinalizeEncoder(void* handle);

FVE_API void FveDestroyEncoder(void* handle);

typedef void(__cdecl* FvePacketCallback)(
    void* userData,
    uint64_t frameIndex,
    int32_t isIdr,
    const uint8_t* data,
    uint32_t size);

FVE_API int32_t FveCreateD3D12H264PacketEncoder(
    const FveEncoderConfig* config,
    FvePacketCallback callback,
    void* userData,
    uint8_t* outSpsPps,
    uint32_t spsPpsCapacity,
    uint32_t* outSpsPpsSize,
    uint32_t* outProfileIdc,
    uint32_t* outLevelIdc,
    void** outHandle);

FVE_API int32_t FveBeginChunk(
    void* handle,
    uint64_t startFrameIndex,
    uint32_t idrPicId);

FVE_API int32_t FveFlushChunk(void* handle);

FVE_API int32_t FveCreateMp4Muxer(
    const FveEncoderConfig* config,
    const uint8_t* spsPps,
    uint32_t spsPpsSize,
    uint32_t profileIdc,
    uint32_t levelIdc,
    void** outMuxer);

FVE_API int32_t FveMuxerWriteVideoPacket(
    void* muxer,
    const uint8_t* data,
    uint32_t size,
    uint64_t frameIndex,
    int32_t isIdr);

FVE_API int32_t FveMuxerWriteAudioFloat(
    void* muxer,
    const float* samples,
    uint32_t sampleCount);

FVE_API int32_t FveMuxerFinalize(void* muxer);

FVE_API void FveDestroyMp4Muxer(void* muxer);

FVE_API uint32_t FveGetLastErrorMessage(wchar_t* buffer, uint32_t bufferChars);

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
    uint32_t bufferBytes);

}
