#include "mf_muxer.h"

#include <algorithm>
#include <cmath>
#include <combaseapi.h>
#include <format>
#include <mfapi.h>

namespace fve
{
    namespace
    {
        std::wstring format_hr(const wchar_t* step, const HRESULT hr)
        {
            return std::format(L"{} failed (0x{:08X})", step, static_cast<unsigned int>(hr));
        }

        uint64_t mul_div_64(const uint64_t value, const uint64_t num, const uint64_t den) noexcept
        {
            const uint64_t q = value / den;
            const uint64_t r = value % den;
            return q * num + r * num / den;
        }

        int16_t float_to_pcm16(const float sample) noexcept
        {
            if (!std::isfinite(sample))
                return 0;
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

        HRESULT check_hr(const HRESULT hr, const wchar_t* step, std::wstring& error_out)
        {
            if (FAILED(hr))
                error_out = format_hr(step, hr);
            return hr;
        }

        int aac_sample_rate_index(const uint32_t sample_rate) noexcept
        {
            constexpr uint32_t k_rates[] = {
                96000u, 88200u, 64000u, 48000u, 44100u, 32000u,
                24000u, 22050u, 16000u, 12000u, 11025u, 8000u
            };
            for (int i = 0; i < static_cast<int>(std::size(k_rates)); ++i)
            {
                if (k_rates[i] == sample_rate)
                    return i;
            }
            return -1;
        }
    }

    mf_muxer::~mf_muxer()
    {
        shutdown();
    }

    HRESULT mf_muxer::initialize(const mf_muxer_config& config, std::wstring& error_out)
    {
        fps_num_ = config.fps_num > 0 ? config.fps_num : 60;
        fps_den_ = config.fps_den > 0 ? config.fps_den : 1;
        audio_sample_rate_ = config.audio_sample_rate;
        audio_channels_ = config.audio_channels;
        sps_pps_annex_b_ = config.sps_pps_annex_b;
        if (audio_sample_rate_ > 0 && audio_channels_ > 0)
        {
            if (config.audio_passthrough != 0)
            {
                if (aac_sample_rate_index(audio_sample_rate_) < 0 || audio_channels_ > 7u)
                {
                    error_out = L"Unsupported audio sample rate or channel count for AAC passthrough";
                    return E_INVALIDARG;
                }
                state_flags_ |= k_flag_has_audio | k_flag_audio_passthrough;
            }
            else
            {
                if (audio_sample_rate_ != 44100u && audio_sample_rate_ != 48000u)
                {
                    error_out = L"Unsupported audio sample rate for MF AAC encoder";
                    return E_INVALIDARG;
                }
                state_flags_ |= k_flag_has_audio;
                state_flags_ &= ~k_flag_audio_passthrough;
            }
        }
        else
        {
            state_flags_ &= ~(k_flag_has_audio | k_flag_audio_passthrough);
        }

        if (const HRESULT com_hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED); SUCCEEDED(com_hr))
        {
            state_flags_ |= k_flag_com_initialized;
            com_init_thread_id_ = GetCurrentThreadId();
        }
        else if (com_hr != RPC_E_CHANGED_MODE)
        {
            return check_hr(com_hr, L"CoInitializeEx", error_out);
        }

        HRESULT hr = check_hr(MFStartup(MF_VERSION, MFSTARTUP_LITE), L"MFStartup", error_out);
        if (FAILED(hr))
            return hr;
        state_flags_ |= k_flag_mf_started;

        Microsoft::WRL::ComPtr<IMFAttributes> attributes;
        hr = check_hr(MFCreateAttributes(&attributes, 4), L"MFCreateAttributes", error_out);
        if (FAILED(hr))
            return hr;

        if (FAILED(hr = check_hr(attributes->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, FALSE), L"SetUINT32(HW)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(attributes->SetUINT32(MF_SINK_WRITER_DISABLE_THROTTLING, TRUE), L"SetUINT32(Throttle)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(attributes->SetGUID(MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType_MPEG4), L"SetGUID(MPEG4)", error_out)))
            return hr;

        hr = check_hr(MFCreateSinkWriterFromURL(config.output_path.c_str(), nullptr, attributes.Get(), &sink_writer_), L"MFCreateSinkWriterFromURL", error_out);
        if (FAILED(hr))
            return hr;

        Microsoft::WRL::ComPtr<IMFMediaType> video_type;
        hr = check_hr(MFCreateMediaType(&video_type), L"MFCreateMediaType(video)", error_out);
        if (FAILED(hr))
            return hr;

        if (FAILED(hr = check_hr(video_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video), L"SetGUID(Video)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(
            video_type->SetGUID(MF_MT_SUBTYPE, config.is_hevc != 0 ? MFVideoFormat_HEVC : MFVideoFormat_H264),
            config.is_hevc != 0 ? L"SetGUID(HEVC)" : L"SetGUID(H264)",
            error_out)))
            return hr;
        if (FAILED(hr = check_hr(video_type->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(std::min<uint64_t>(config.video_bitrate, 0xFFFFFFFFull))), L"SetUINT32(Bitrate)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(video_type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive), L"SetUINT32(Interlace)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(MFSetAttributeSize(video_type.Get(), MF_MT_FRAME_SIZE, config.width, config.height), L"MFSetAttributeSize", error_out)))
            return hr;
        if (FAILED(hr = check_hr(MFSetAttributeRatio(video_type.Get(), MF_MT_FRAME_RATE, fps_num_, fps_den_), L"MFSetAttributeRatio(FPS)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(MFSetAttributeRatio(video_type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1), L"MFSetAttributeRatio(PAR)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(video_type->SetUINT32(MF_MT_MPEG2_PROFILE, config.profile_idc), L"SetUINT32(Profile)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(video_type->SetUINT32(MF_MT_MPEG2_LEVEL, config.level_idc), L"SetUINT32(Level)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(video_type->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709), L"SetUINT32(Primaries)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(video_type->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709), L"SetUINT32(Transfer)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(video_type->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709), L"SetUINT32(Matrix)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(video_type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235), L"SetUINT32(Range)", error_out)))
            return hr;

        if (!sps_pps_annex_b_.empty())
        {
            if (FAILED(hr = check_hr(
                video_type->SetBlob(MF_MT_MPEG_SEQUENCE_HEADER, sps_pps_annex_b_.data(), static_cast<UINT32>(sps_pps_annex_b_.size())),
                L"SetBlob(SpsPps)",
                error_out)))
            {
                return hr;
            }
        }

        if (FAILED(hr = check_hr(sink_writer_->AddStream(video_type.Get(), &video_stream_index_), L"AddStream(video)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(sink_writer_->SetInputMediaType(video_stream_index_, video_type.Get(), nullptr), L"SetInputMediaType(video)", error_out)))
            return hr;

        if ((state_flags_ & k_flag_has_audio) != 0)
        {
            Microsoft::WRL::ComPtr<IMFMediaType> audio_out_type;
            if (FAILED(hr = check_hr(MFCreateMediaType(&audio_out_type), L"MFCreateMediaType(audioOut)", error_out)))
                return hr;

            const uint32_t bitrate = config.audio_bitrate > 0 ? config.audio_bitrate : 192000u;
            const uint32_t avg_bytes = std::max(1u, bitrate / 8u);
            const uint32_t profile_level = (audio_sample_rate_ > 48000u || audio_channels_ > 2u) ? 0x2Bu : 0x29u;
            if (FAILED(hr = check_hr(audio_out_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio), L"SetGUID(Audio)", error_out)))
                return hr;
            if (FAILED(hr = check_hr(audio_out_type->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC), L"SetGUID(AAC)", error_out)))
                return hr;
            if (FAILED(hr = check_hr(audio_out_type->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16), L"SetUINT32(BitsOut)", error_out)))
                return hr;
            if (FAILED(hr = check_hr(audio_out_type->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, audio_sample_rate_), L"SetUINT32(RateOut)", error_out)))
                return hr;
            if (FAILED(hr = check_hr(audio_out_type->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, audio_channels_), L"SetUINT32(ChOut)", error_out)))
                return hr;
            if (FAILED(hr = check_hr(audio_out_type->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, avg_bytes), L"SetUINT32(AvgBytesOut)", error_out)))
                return hr;
            if (FAILED(hr = check_hr(audio_out_type->SetUINT32(MF_MT_AAC_PAYLOAD_TYPE, 0), L"SetUINT32(AacPayload)", error_out)))
                return hr;
            if (FAILED(hr = check_hr(audio_out_type->SetUINT32(MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, profile_level), L"SetUINT32(AacProfile)", error_out)))
                return hr;

            if ((state_flags_ & k_flag_audio_passthrough) != 0)
            {
                const auto freq_idx = static_cast<uint8_t>(aac_sample_rate_index(audio_sample_rate_));
                const uint8_t user_data[14] = {
                    0x00, 0x00,
                    static_cast<uint8_t>(profile_level & 0xFFu), 0x00,
                    0x00, 0x00,
                    0x00, 0x00,
                    0x00, 0x00, 0x00, 0x00,
                    static_cast<uint8_t>((2u << 3) | (freq_idx >> 1)),
                    static_cast<uint8_t>(((freq_idx & 1u) << 7) | ((audio_channels_ & 0x0Fu) << 3))
                };
                if (FAILED(hr = check_hr(audio_out_type->SetBlob(MF_MT_USER_DATA, user_data, sizeof(user_data)), L"SetBlob(AacUserData)", error_out)))
                    return hr;
            }

            if (FAILED(hr = check_hr(sink_writer_->AddStream(audio_out_type.Get(), &audio_stream_index_), L"AddStream(audio)", error_out)))
                return hr;

            if ((state_flags_ & k_flag_audio_passthrough) != 0)
            {
                if (FAILED(hr = check_hr(sink_writer_->SetInputMediaType(audio_stream_index_, audio_out_type.Get(), nullptr), L"SetInputMediaType(audioAac)", error_out)))
                    return hr;
            }
            else
            {
                Microsoft::WRL::ComPtr<IMFMediaType> audio_in_type;
                if (FAILED(hr = check_hr(MFCreateMediaType(&audio_in_type), L"MFCreateMediaType(audioIn)", error_out)))
                    return hr;

                const uint32_t block_align = audio_channels_ * 2;
                if (FAILED(hr = check_hr(audio_in_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio), L"SetGUID(AudioIn)", error_out)))
                    return hr;
                if (FAILED(hr = check_hr(audio_in_type->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM), L"SetGUID(PCM)", error_out)))
                    return hr;
                if (FAILED(hr = check_hr(audio_in_type->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16), L"SetUINT32(BitsIn)", error_out)))
                    return hr;
                if (FAILED(hr = check_hr(audio_in_type->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, audio_sample_rate_), L"SetUINT32(RateIn)", error_out)))
                    return hr;
                if (FAILED(hr = check_hr(audio_in_type->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, audio_channels_), L"SetUINT32(ChIn)", error_out)))
                    return hr;
                if (FAILED(hr = check_hr(audio_in_type->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, block_align), L"SetUINT32(BlockAlign)", error_out)))
                    return hr;
                if (FAILED(hr = check_hr(audio_in_type->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, audio_sample_rate_ * block_align), L"SetUINT32(AvgBytesIn)", error_out)))
                    return hr;

                if (FAILED(hr = check_hr(sink_writer_->SetInputMediaType(audio_stream_index_, audio_in_type.Get(), nullptr), L"SetInputMediaType(audio)", error_out)))
                    return hr;
            }
        }

        return check_hr(sink_writer_->BeginWriting(), L"BeginWriting", error_out);
    }

    HRESULT mf_muxer::write_video_frame(const uint8_t* data, const size_t size, const uint64_t frame_index, const bool is_idr, std::wstring& error_out)
    {
        if (size > 0 && data == nullptr)
            return E_INVALIDARG;

        std::scoped_lock lock(write_mutex_);
        if (!sink_writer_ || (state_flags_ & k_flag_finalized) != 0)
            return E_UNEXPECTED;

        const size_t header_size = is_idr ? sps_pps_annex_b_.size() : 0;
        const size_t total_size = header_size + size;

        Microsoft::WRL::ComPtr<IMFMediaBuffer> buffer;
        HRESULT hr = check_hr(MFCreateMemoryBuffer(static_cast<DWORD>(total_size), &buffer), L"MFCreateMemoryBuffer(video)", error_out);
        if (FAILED(hr))
            return hr;

        BYTE* dest = nullptr;
        if (FAILED(hr = check_hr(buffer->Lock(&dest, nullptr, nullptr), L"IMFMediaBuffer::Lock(video)", error_out)))
            return hr;

        if (header_size > 0)
            std::memcpy(dest, sps_pps_annex_b_.data(), header_size);
        if (size > 0)
            std::memcpy(dest + header_size, data, size);

        if (FAILED(hr = check_hr(buffer->Unlock(), L"IMFMediaBuffer::Unlock(video)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(buffer->SetCurrentLength(static_cast<DWORD>(total_size)), L"SetCurrentLength(video)", error_out)))
            return hr;

        Microsoft::WRL::ComPtr<IMFSample> sample;
        if (FAILED(hr = check_hr(MFCreateSample(&sample), L"MFCreateSample(video)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(sample->AddBuffer(buffer.Get()), L"AddBuffer(video)", error_out)))
            return hr;

        const uint64_t pts = mul_div_64(frame_index, 10000000ull * fps_den_, fps_num_);
        const uint64_t next_pts = mul_div_64(frame_index + 1, 10000000ull * fps_den_, fps_num_);
        if (FAILED(hr = check_hr(sample->SetSampleTime(static_cast<LONGLONG>(pts)), L"SetSampleTime(video)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(sample->SetSampleDuration(static_cast<LONGLONG>(next_pts - pts)), L"SetSampleDuration(video)", error_out)))
            return hr;
        if (is_idr)
        {
            if (FAILED(hr = check_hr(sample->SetUINT32(MFSampleExtension_CleanPoint, 1), L"SetUINT32(CleanPoint)", error_out)))
                return hr;
        }

        hr = check_hr(sink_writer_->WriteSample(video_stream_index_, sample.Get()), L"WriteSample(video)", error_out);
        if (SUCCEEDED(hr))
            state_flags_ |= k_flag_has_video_sample;
        return hr;
    }

    HRESULT mf_muxer::write_audio_float(const float* samples, const uint32_t sample_count, std::wstring& error_out)
    {
        if (sample_count > 0 && samples == nullptr)
            return E_INVALIDARG;

        std::scoped_lock lock(write_mutex_);
        if ((state_flags_ & k_flag_has_audio) == 0 || sample_count == 0)
            return S_OK;
        if (!sink_writer_ || (state_flags_ & (k_flag_finalized | k_flag_audio_passthrough)) != 0)
            return E_UNEXPECTED;

        const uint32_t frame_count = sample_count / audio_channels_;
        if (frame_count == 0)
            return S_OK;

        const uint32_t aligned_samples = frame_count * audio_channels_;
        pcm_scratch_.resize(aligned_samples);
        for (uint32_t i = 0; i < aligned_samples; ++i)
            pcm_scratch_[i] = float_to_pcm16(samples[i]);

        const auto byte_count = static_cast<DWORD>(aligned_samples * sizeof(int16_t));
        Microsoft::WRL::ComPtr<IMFMediaBuffer> buffer;
        HRESULT hr = check_hr(MFCreateMemoryBuffer(byte_count, &buffer), L"MFCreateMemoryBuffer(audio)", error_out);
        if (FAILED(hr))
            return hr;

        BYTE* dest = nullptr;
        if (FAILED(hr = check_hr(buffer->Lock(&dest, nullptr, nullptr), L"IMFMediaBuffer::Lock(audio)", error_out)))
            return hr;

        std::memcpy(dest, pcm_scratch_.data(), byte_count);
        if (FAILED(hr = check_hr(buffer->Unlock(), L"IMFMediaBuffer::Unlock(audio)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(buffer->SetCurrentLength(byte_count), L"SetCurrentLength(audio)", error_out)))
            return hr;

        Microsoft::WRL::ComPtr<IMFSample> sample;
        if (FAILED(hr = check_hr(MFCreateSample(&sample), L"MFCreateSample(audio)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(sample->AddBuffer(buffer.Get()), L"AddBuffer(audio)", error_out)))
            return hr;

        const uint64_t pts = mul_div_64(total_audio_frames_, 10000000ull, audio_sample_rate_);
        const uint64_t next_pts = mul_div_64(total_audio_frames_ + frame_count, 10000000ull, audio_sample_rate_);

        if (FAILED(hr = check_hr(sample->SetSampleTime(static_cast<LONGLONG>(pts)), L"SetSampleTime(audio)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(sample->SetSampleDuration(static_cast<LONGLONG>(next_pts - pts)), L"SetSampleDuration(audio)", error_out)))
            return hr;

        hr = check_hr(sink_writer_->WriteSample(audio_stream_index_, sample.Get()), L"WriteSample(audio)", error_out);
        if (SUCCEEDED(hr))
            total_audio_frames_ += frame_count;
        return hr;
    }

    HRESULT mf_muxer::write_audio_aac(const uint8_t* data, const uint32_t size, const uint32_t sample_frames, std::wstring& error_out)
    {
        if (size > 0 && data == nullptr)
            return E_INVALIDARG;

        std::scoped_lock lock(write_mutex_);
        if ((state_flags_ & k_flag_has_audio) == 0 || size == 0 || sample_frames == 0)
            return S_OK;
        if ((state_flags_ & k_flag_audio_passthrough) == 0 || !sink_writer_ || (state_flags_ & k_flag_finalized) != 0)
            return E_UNEXPECTED;

        Microsoft::WRL::ComPtr<IMFMediaBuffer> buffer;
        HRESULT hr = check_hr(MFCreateMemoryBuffer(size, &buffer), L"MFCreateMemoryBuffer(audioAac)", error_out);
        if (FAILED(hr))
            return hr;

        BYTE* dest = nullptr;
        if (FAILED(hr = check_hr(buffer->Lock(&dest, nullptr, nullptr), L"IMFMediaBuffer::Lock(audioAac)", error_out)))
            return hr;

        std::memcpy(dest, data, size);
        if (FAILED(hr = check_hr(buffer->Unlock(), L"IMFMediaBuffer::Unlock(audioAac)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(buffer->SetCurrentLength(size), L"SetCurrentLength(audioAac)", error_out)))
            return hr;

        Microsoft::WRL::ComPtr<IMFSample> sample;
        if (FAILED(hr = check_hr(MFCreateSample(&sample), L"MFCreateSample(audioAac)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(sample->AddBuffer(buffer.Get()), L"AddBuffer(audioAac)", error_out)))
            return hr;

        const uint64_t pts = mul_div_64(total_audio_frames_, 10000000ull, audio_sample_rate_);
        const uint64_t next_pts = mul_div_64(total_audio_frames_ + sample_frames, 10000000ull, audio_sample_rate_);

        if (FAILED(hr = check_hr(sample->SetSampleTime(static_cast<LONGLONG>(pts)), L"SetSampleTime(audioAac)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(sample->SetSampleDuration(static_cast<LONGLONG>(next_pts - pts)), L"SetSampleDuration(audioAac)", error_out)))
            return hr;
        if (FAILED(hr = check_hr(sample->SetUINT32(MFSampleExtension_CleanPoint, 1), L"SetUINT32(CleanPointAudio)", error_out)))
            return hr;

        hr = check_hr(sink_writer_->WriteSample(audio_stream_index_, sample.Get()), L"WriteSample(audioAac)", error_out);
        if (SUCCEEDED(hr))
            total_audio_frames_ += sample_frames;
        return hr;
    }

    HRESULT mf_muxer::finalize(std::wstring& error_out)
    {
        std::scoped_lock lock(write_mutex_);
        if ((state_flags_ & k_flag_finalized) != 0)
            return S_OK;
        state_flags_ |= k_flag_finalized;

        if (!sink_writer_)
            return S_OK;

        HRESULT hr = S_OK;
        if ((state_flags_ & k_flag_has_video_sample) != 0)
            hr = check_hr(sink_writer_->Finalize(), L"IMFSinkWriter::Finalize", error_out);
        sink_writer_.Reset();
        return hr;
    }

    void mf_muxer::shutdown()
    {
        {
            std::scoped_lock lock(write_mutex_);
            sink_writer_.Reset();
        }
        if ((state_flags_ & k_flag_mf_started) != 0)
        {
            static_cast<void>(MFShutdown());
            state_flags_ &= ~k_flag_mf_started;
        }
        if ((state_flags_ & k_flag_com_initialized) != 0)
        {
            if (GetCurrentThreadId() == com_init_thread_id_)
                CoUninitialize();
            state_flags_ &= ~k_flag_com_initialized;
            com_init_thread_id_ = 0;
        }
    }
}
