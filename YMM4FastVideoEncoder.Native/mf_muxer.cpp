#include "mf_muxer.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <mfapi.h>
#include <mferror.h>
#include <codecapi.h>
#include <wmcodecdsp.h>

namespace fve
{
    namespace
    {
        std::wstring FormatHr(const wchar_t* step, HRESULT hr)
        {
            wchar_t buf[256];
            swprintf_s(buf, L"%s failed (0x%08X)", step, static_cast<unsigned int>(hr));
            return buf;
        }

        uint64_t MulDiv64(uint64_t value, uint64_t num, uint64_t den) noexcept
        {
            const uint64_t q = value / den;
            const uint64_t r = value % den;
            return q * num + (r * num) / den;
        }

        int16_t FloatToPcm16(float sample) noexcept
        {
            if (sample >= 1.0f)
                return 32767;
            if (sample <= -1.0f)
                return -32768;
            const long v = std::lround(sample * 32767.0f);
            if (v > 32767)
                return 32767;
            if (v < -32768)
                return -32768;
            return static_cast<int16_t>(v);
        }
    }

    MfMuxer::~MfMuxer()
    {
        Shutdown();
    }

    HRESULT MfMuxer::Initialize(const MfMuxerConfig& config, std::wstring& errorOut)
    {
        fpsNum_ = config.fpsNum > 0 ? config.fpsNum : 60;
        fpsDen_ = config.fpsDen > 0 ? config.fpsDen : 1;
        audioSampleRate_ = config.audioSampleRate;
        audioChannels_ = config.audioChannels;
        spsPpsAnnexB_ = config.spsPpsAnnexB;
        hasAudio_ = audioSampleRate_ > 0 && audioChannels_ > 0;

        HRESULT hr = MFStartup(MF_VERSION, MFSTARTUP_LITE);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"MFStartup", hr);
            return hr;
        }
        mfStarted_ = true;

        Microsoft::WRL::ComPtr<IMFAttributes> attributes;
        hr = MFCreateAttributes(&attributes, 4);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"MFCreateAttributes", hr);
            return hr;
        }

        attributes->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, FALSE);
        attributes->SetUINT32(MF_SINK_WRITER_DISABLE_THROTTLING, TRUE);
        attributes->SetGUID(MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType_MPEG4);

        hr = MFCreateSinkWriterFromURL(config.outputPath.c_str(), nullptr, attributes.Get(), &sinkWriter_);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"MFCreateSinkWriterFromURL", hr);
            return hr;
        }

        Microsoft::WRL::ComPtr<IMFMediaType> videoType;
        hr = MFCreateMediaType(&videoType);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"MFCreateMediaType(video)", hr);
            return hr;
        }

        videoType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        videoType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
        videoType->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(std::min<uint64_t>(config.videoBitrate, 0xFFFFFFFFull)));
        videoType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        MFSetAttributeSize(videoType.Get(), MF_MT_FRAME_SIZE, config.width, config.height);
        MFSetAttributeRatio(videoType.Get(), MF_MT_FRAME_RATE, fpsNum_, fpsDen_);
        MFSetAttributeRatio(videoType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        videoType->SetUINT32(MF_MT_MPEG2_PROFILE, config.profileIdc);
        videoType->SetUINT32(MF_MT_MPEG2_LEVEL, config.levelIdc);
        videoType->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
        videoType->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
        videoType->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
        videoType->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
        if (!spsPpsAnnexB_.empty())
        {
            videoType->SetBlob(
                MF_MT_MPEG_SEQUENCE_HEADER,
                spsPpsAnnexB_.data(),
                static_cast<UINT32>(spsPpsAnnexB_.size()));
        }

        hr = sinkWriter_->AddStream(videoType.Get(), &videoStreamIndex_);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"AddStream(video)", hr);
            return hr;
        }

        hr = sinkWriter_->SetInputMediaType(videoStreamIndex_, videoType.Get(), nullptr);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"SetInputMediaType(video)", hr);
            return hr;
        }

        if (hasAudio_)
        {
            Microsoft::WRL::ComPtr<IMFMediaType> audioOutType;
            hr = MFCreateMediaType(&audioOutType);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"MFCreateMediaType(audioOut)", hr);
                return hr;
            }

            const uint32_t bitrate = config.audioBitrate > 0 ? config.audioBitrate : 192000;
            audioOutType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
            audioOutType->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC);
            audioOutType->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            audioOutType->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, audioSampleRate_);
            audioOutType->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, audioChannels_);
            audioOutType->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, bitrate / 8);
            audioOutType->SetUINT32(MF_MT_AAC_PAYLOAD_TYPE, 0);
            audioOutType->SetUINT32(MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29);

            hr = sinkWriter_->AddStream(audioOutType.Get(), &audioStreamIndex_);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"AddStream(audio)", hr);
                return hr;
            }

            Microsoft::WRL::ComPtr<IMFMediaType> audioInType;
            hr = MFCreateMediaType(&audioInType);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"MFCreateMediaType(audioIn)", hr);
                return hr;
            }

            const uint32_t blockAlign = audioChannels_ * 2;
            audioInType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
            audioInType->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM);
            audioInType->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            audioInType->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, audioSampleRate_);
            audioInType->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, audioChannels_);
            audioInType->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, blockAlign);
            audioInType->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, audioSampleRate_ * blockAlign);

            hr = sinkWriter_->SetInputMediaType(audioStreamIndex_, audioInType.Get(), nullptr);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"SetInputMediaType(audio)", hr);
                return hr;
            }
        }

        hr = sinkWriter_->BeginWriting();
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"BeginWriting", hr);
            return hr;
        }

        return S_OK;
    }

    HRESULT MfMuxer::WriteVideoFrame(const uint8_t* data, size_t size, uint64_t frameIndex, bool isIdr, std::wstring& errorOut)
    {
        if (!sinkWriter_ || finalized_)
            return E_UNEXPECTED;

        const size_t headerSize = isIdr ? spsPpsAnnexB_.size() : 0;
        const size_t totalSize = headerSize + size;

        Microsoft::WRL::ComPtr<IMFMediaBuffer> buffer;
        HRESULT hr = MFCreateMemoryBuffer(static_cast<DWORD>(totalSize), &buffer);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"MFCreateMemoryBuffer(video)", hr);
            return hr;
        }

        BYTE* dest = nullptr;
        hr = buffer->Lock(&dest, nullptr, nullptr);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"IMFMediaBuffer::Lock(video)", hr);
            return hr;
        }

        if (headerSize > 0)
            std::memcpy(dest, spsPpsAnnexB_.data(), headerSize);
        if (size > 0)
            std::memcpy(dest + headerSize, data, size);

        buffer->Unlock();
        buffer->SetCurrentLength(static_cast<DWORD>(totalSize));

        Microsoft::WRL::ComPtr<IMFSample> sample;
        hr = MFCreateSample(&sample);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"MFCreateSample(video)", hr);
            return hr;
        }

        sample->AddBuffer(buffer.Get());

        const uint64_t pts = MulDiv64(frameIndex, 10000000ull * fpsDen_, fpsNum_);
        const uint64_t nextPts = MulDiv64(frameIndex + 1, 10000000ull * fpsDen_, fpsNum_);
        sample->SetSampleTime(static_cast<LONGLONG>(pts));
        sample->SetSampleDuration(static_cast<LONGLONG>(nextPts - pts));
        if (isIdr)
            sample->SetUINT32(MFSampleExtension_CleanPoint, 1);

        std::lock_guard<std::mutex> lock(writeMutex_);
        hr = sinkWriter_->WriteSample(videoStreamIndex_, sample.Get());
        if (FAILED(hr))
            errorOut = FormatHr(L"WriteSample(video)", hr);
        return hr;
    }

    HRESULT MfMuxer::WriteAudioFloat(const float* samples, uint32_t sampleCount, std::wstring& errorOut)
    {
        if (!hasAudio_ || sampleCount == 0)
            return S_OK;
        if (!sinkWriter_ || finalized_)
            return E_UNEXPECTED;

        const uint32_t frameCount = sampleCount / audioChannels_;
        if (frameCount == 0)
            return S_OK;

        const uint32_t alignedSamples = frameCount * audioChannels_;
        pcmScratch_.resize(alignedSamples);
        for (uint32_t i = 0; i < alignedSamples; ++i)
            pcmScratch_[i] = FloatToPcm16(samples[i]);

        const DWORD byteCount = static_cast<DWORD>(alignedSamples * sizeof(int16_t));
        Microsoft::WRL::ComPtr<IMFMediaBuffer> buffer;
        HRESULT hr = MFCreateMemoryBuffer(byteCount, &buffer);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"MFCreateMemoryBuffer(audio)", hr);
            return hr;
        }

        BYTE* dest = nullptr;
        hr = buffer->Lock(&dest, nullptr, nullptr);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"IMFMediaBuffer::Lock(audio)", hr);
            return hr;
        }

        std::memcpy(dest, pcmScratch_.data(), byteCount);
        buffer->Unlock();
        buffer->SetCurrentLength(byteCount);

        Microsoft::WRL::ComPtr<IMFSample> sample;
        hr = MFCreateSample(&sample);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"MFCreateSample(audio)", hr);
            return hr;
        }

        sample->AddBuffer(buffer.Get());

        const uint64_t pts = MulDiv64(totalAudioFrames_, 10000000ull, audioSampleRate_);
        const uint64_t nextPts = MulDiv64(totalAudioFrames_ + frameCount, 10000000ull, audioSampleRate_);
        totalAudioFrames_ += frameCount;

        sample->SetSampleTime(static_cast<LONGLONG>(pts));
        sample->SetSampleDuration(static_cast<LONGLONG>(nextPts - pts));

        std::lock_guard<std::mutex> lock(writeMutex_);
        hr = sinkWriter_->WriteSample(audioStreamIndex_, sample.Get());
        if (FAILED(hr))
            errorOut = FormatHr(L"WriteSample(audio)", hr);
        return hr;
    }

    HRESULT MfMuxer::Finalize(std::wstring& errorOut)
    {
        if (finalized_)
            return S_OK;
        finalized_ = true;

        if (!sinkWriter_)
            return S_OK;

        std::lock_guard<std::mutex> lock(writeMutex_);
        const HRESULT hr = sinkWriter_->Finalize();
        if (FAILED(hr))
            errorOut = FormatHr(L"IMFSinkWriter::Finalize", hr);
        sinkWriter_.Reset();
        return hr;
    }

    void MfMuxer::Shutdown()
    {
        sinkWriter_.Reset();
        if (mfStarted_)
        {
            MFShutdown();
            mfStarted_ = false;
        }
    }
}
