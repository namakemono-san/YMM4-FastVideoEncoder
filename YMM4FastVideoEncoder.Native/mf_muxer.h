#pragma once

#include <cstdint>
#include <mutex>
#include <string>
#include <vector>
#include <wrl/client.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>

namespace fve
{
    struct MfMuxerConfig
    {
        std::wstring outputPath;
        uint32_t width = 0;
        uint32_t height = 0;
        uint32_t fpsNum = 60;
        uint32_t fpsDen = 1;
        uint64_t videoBitrate = 12000000;
        uint32_t profileIdc = 100;
        uint32_t levelIdc = 42;
        uint32_t audioSampleRate = 48000;
        uint32_t audioChannels = 2;
        uint32_t audioBitrate = 192000;
        std::vector<uint8_t> spsPpsAnnexB;
    };

    class MfMuxer
    {
    public:
        MfMuxer() = default;
        ~MfMuxer();

        MfMuxer(const MfMuxer&) = delete;
        MfMuxer& operator=(const MfMuxer&) = delete;

        HRESULT Initialize(const MfMuxerConfig& config, std::wstring& errorOut);
        HRESULT WriteVideoFrame(const uint8_t* data, size_t size, uint64_t frameIndex, bool isIdr, std::wstring& errorOut);
        HRESULT WriteAudioFloat(const float* samples, uint32_t sampleCount, std::wstring& errorOut);
        HRESULT Finalize(std::wstring& errorOut);

    private:
        void Shutdown();

        std::mutex writeMutex_;
        Microsoft::WRL::ComPtr<IMFSinkWriter> sinkWriter_;
        DWORD videoStreamIndex_ = 0;
        DWORD audioStreamIndex_ = 0;
        bool hasAudio_ = false;
        bool mfStarted_ = false;
        bool finalized_ = false;
        uint32_t fpsNum_ = 60;
        uint32_t fpsDen_ = 1;
        uint32_t audioSampleRate_ = 48000;
        uint32_t audioChannels_ = 2;
        uint64_t totalAudioFrames_ = 0;
        std::vector<uint8_t> spsPpsAnnexB_;
        std::vector<int16_t> pcmScratch_;
    };
}
