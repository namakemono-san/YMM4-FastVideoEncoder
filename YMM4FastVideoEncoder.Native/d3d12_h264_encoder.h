#pragma once

#include "encoder_api.h"
#include "mf_muxer.h"

#include <array>
#include <cstdint>
#include <deque>
#include <string>
#include <vector>
#include <wrl/client.h>
#include <d3d11_4.h>
#include <d3d12.h>
#include <d3d12video.h>
#include <dxgi1_4.h>

namespace fve
{
    HRESULT ProbeD3D12H264Support(
        ID3D11Device* d3d11Device,
        uint32_t width,
        uint32_t height,
        uint32_t fpsNum,
        uint32_t fpsDen,
        FveProbeResult& result,
        std::wstring& errorOut);

    class D3D12H264Encoder
    {
    public:
        static constexpr uint32_t kSlotCount = 4;
        static constexpr uint32_t kDpbCount = 2;

        D3D12H264Encoder() = default;
        ~D3D12H264Encoder();

        D3D12H264Encoder(const D3D12H264Encoder&) = delete;
        D3D12H264Encoder& operator=(const D3D12H264Encoder&) = delete;

        HRESULT Initialize(const FveEncoderConfig& config, std::wstring& errorOut);
        HRESULT InitializePacketMode(
            const FveEncoderConfig& config,
            FvePacketCallback callback,
            void* userData,
            std::vector<uint8_t>& outSpsPps,
            uint32_t& outProfileIdc,
            uint32_t& outLevelIdc,
            std::wstring& errorOut);
        HRESULT BeginChunk(uint64_t startFrameIndex, uint32_t idrPicId, std::wstring& errorOut);
        HRESULT FlushChunk(std::wstring& errorOut);
        HRESULT EncodeD3D11Texture(ID3D11Texture2D* texture, bool reusePreviousInput, std::wstring& errorOut);
        HRESULT EncodeBgraBuffer(const uint8_t* bgraData, uint32_t stride, bool reusePreviousInput, std::wstring& errorOut);
        HRESULT WriteAudioFloat(const float* samples, uint32_t sampleCount, std::wstring& errorOut);
        HRESULT Finalize(std::wstring& errorOut);

    private:
        struct FrameSlot
        {
            Microsoft::WRL::ComPtr<ID3D12CommandAllocator> vpAllocator;
            Microsoft::WRL::ComPtr<ID3D12CommandAllocator> encAllocator;
            Microsoft::WRL::ComPtr<ID3D12CommandAllocator> copyAllocator;
            Microsoft::WRL::ComPtr<ID3D12Resource> nv12Input;
            Microsoft::WRL::ComPtr<ID3D12Resource> compressedBitstream;
            Microsoft::WRL::ComPtr<ID3D12Resource> rawMetadata;
            Microsoft::WRL::ComPtr<ID3D12Resource> resolvedMetadata;
            Microsoft::WRL::ComPtr<ID3D12Resource> bitstreamReadback;
            Microsoft::WRL::ComPtr<ID3D11Texture2D> sharedBgraD3D11;
            Microsoft::WRL::ComPtr<ID3D12Resource> sharedBgraD3D12;
            uint64_t frameIndex = 0;
            bool isIdr = false;
            bool pendingEncode = false;
            bool pendingCopy = false;
            uint64_t vpFenceValue = 0;
            uint64_t encFenceValue = 0;
            uint64_t copyFenceValue = 0;
            uint64_t copyBytes = 0;
            uint64_t writtenSubregions = 0;
            std::vector<std::pair<uint64_t, uint64_t>> subregionRanges;
        };

        HRESULT InitializeCore(
            const FveEncoderConfig& config,
            std::vector<uint8_t>& outSpsPps,
            uint32_t& outProfileIdc,
            uint32_t& outLevelIdc,
            std::wstring& errorOut);
        HRESULT EnsureD3D11Interop(ID3D11Device* device, std::wstring& errorOut);
        HRESULT SubmitFrame(uint32_t slotIdx, uint32_t nv12Idx, bool runVideoProcess, std::wstring& errorOut);
        HRESULT PumpCompleted(std::wstring& errorOut);
        HRESULT FlushNextEncode(std::wstring& errorOut);
        HRESULT FlushNextCopy(std::wstring& errorOut);
        HRESULT WaitForSlotAvailable(uint32_t slotIdx, std::wstring& errorOut);
        HRESULT WaitFence(ID3D12Fence* fence, HANDLE eventHandle, uint64_t value, std::wstring& errorOut);
        void Cleanup();

        uint32_t width_ = 0;
        uint32_t height_ = 0;
        uint32_t fpsNum_ = 60;
        uint32_t fpsDen_ = 1;
        uint32_t gopLength_ = 120;
        uint32_t maxSubregions_ = 1;
        uint64_t bitstreamBufferSize_ = 0;
        uint64_t rawMetadataBufferSize_ = 0;
        uint64_t resolvedMetadataBufferSize_ = 0;
        bool requireTextureArrays_ = false;
        bool finalized_ = false;

        D3D12_VIDEO_ENCODER_PROFILE_H264 h264Profile_ = D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH;
        D3D12_VIDEO_ENCODER_LEVELS_H264 h264Level_ = D3D12_VIDEO_ENCODER_LEVELS_H264_42;
        D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264 h264Config_{};
        D3D12_VIDEO_ENCODER_SEQUENCE_GOP_STRUCTURE_H264 h264Gop_{};
        D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE rateControlMode_ = D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR;
        D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAGS rateControlFlags_ = D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_NONE;
        bool useRateControlExt1_ = false;
        D3D12_VIDEO_ENCODER_RATE_CONTROL_VBR vbrConfig_{};
        D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR cbrConfig_{};
        D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP cqpConfig_{};
        D3D12_VIDEO_ENCODER_RATE_CONTROL_VBR1 vbr1Config_{};
        D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR1 cbr1Config_{};
        D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP1 cqp1Config_{};
        DXGI_COLOR_SPACE_TYPE nv12ColorSpace_ = DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709;

        LUID adapterLuid_{};
        Microsoft::WRL::ComPtr<ID3D12Device> device_;
        Microsoft::WRL::ComPtr<ID3D12VideoDevice3> videoDevice_;
        Microsoft::WRL::ComPtr<ID3D12CommandQueue> vpQueue_;
        Microsoft::WRL::ComPtr<ID3D12CommandQueue> encQueue_;
        Microsoft::WRL::ComPtr<ID3D12CommandQueue> copyQueue_;
        Microsoft::WRL::ComPtr<ID3D12VideoProcessCommandList> vpCmdList_;
        Microsoft::WRL::ComPtr<ID3D12VideoEncodeCommandList2> encCmdList_;
        Microsoft::WRL::ComPtr<ID3D12GraphicsCommandList> copyCmdList_;
        Microsoft::WRL::ComPtr<ID3D12VideoProcessor> videoProcessor_;
        Microsoft::WRL::ComPtr<ID3D12VideoEncoder> videoEncoder_;
        Microsoft::WRL::ComPtr<ID3D12VideoEncoderHeap> videoEncoderHeap_;

        Microsoft::WRL::ComPtr<ID3D12Resource> dpbArray_;
        std::array<Microsoft::WRL::ComPtr<ID3D12Resource>, kDpbCount> dpbTextures_;

        Microsoft::WRL::ComPtr<ID3D12Fence> vpFence_;
        Microsoft::WRL::ComPtr<ID3D12Fence> encFence_;
        Microsoft::WRL::ComPtr<ID3D12Fence> copyFence_;
        HANDLE vpEvent_ = nullptr;
        HANDLE encEvent_ = nullptr;
        HANDLE copyEvent_ = nullptr;
        uint64_t vpFenceValue_ = 0;
        uint64_t encFenceValue_ = 0;
        uint64_t copyFenceValue_ = 0;

        Microsoft::WRL::ComPtr<ID3D11Device> d3d11Device_;
        Microsoft::WRL::ComPtr<ID3D11Device5> d3d11Device5_;
        Microsoft::WRL::ComPtr<ID3D11DeviceContext4> d3d11Context4_;
        Microsoft::WRL::ComPtr<ID3D11Fence> d3d11Fence_;
        Microsoft::WRL::ComPtr<ID3D12Fence> d3d12SharedFence_;
        uint64_t sharedFenceValue_ = 0;

        std::array<FrameSlot, kSlotCount> slots_;
        std::array<uint64_t, kSlotCount> nv12LastEncFence_{};
        std::deque<uint32_t> encodeOrder_;
        std::deque<uint32_t> copyOrder_;
        std::vector<uint8_t> nalScratch_;

        uint64_t totalFrames_ = 0;
        uint64_t currentFrameIndex_ = 0;
        uint32_t frameInGop_ = 0;
        uint32_t idrPicId_ = 0;
        bool forceNextIdr_ = true;
        uint32_t prevFrameNum_ = 0;
        uint32_t prevPoc_ = 0;
        uint32_t nextSlot_ = 0;
        int32_t lastValidNv12Slot_ = -1;

        FvePacketCallback packetCallback_ = nullptr;
        void* packetUserData_ = nullptr;
        MfMuxer muxer_;
    };
}
