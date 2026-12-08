#pragma once

#include <cstdint>
#include <mutex>
#include <string>
#include <vector>
#include <wrl/client.h>
#include <mfidl.h>
#include <mfreadwrite.h>

namespace fve
{
    struct mf_muxer_config
    {
        std::wstring output_path;
        std::vector<uint8_t> sps_pps_annex_b;
        uint64_t video_bitrate = 12000000;
        uint32_t width = 0;
        uint32_t height = 0;
        uint32_t fps_num = 60;
        uint32_t fps_den = 1;
        uint32_t profile_idc = 100;
        uint32_t level_idc = 42;
        uint32_t audio_sample_rate = 48000;
        uint32_t audio_channels = 2;
        uint32_t audio_bitrate = 192000;
        uint32_t audio_passthrough = 0;
        uint32_t is_hevc = 0;
    };

    class mf_muxer
    {
    public:
        mf_muxer() = default;
        ~mf_muxer();

        mf_muxer(const mf_muxer&) = delete;
        mf_muxer& operator=(const mf_muxer&) = delete;
        mf_muxer(mf_muxer&&) = delete;
        mf_muxer& operator=(mf_muxer&&) = delete;

        HRESULT initialize(const mf_muxer_config& config, std::wstring& error_out);
        HRESULT write_video_frame(const uint8_t* data, size_t size, uint64_t frame_index, bool is_idr, std::wstring& error_out);
        HRESULT write_audio_float(const float* samples, uint32_t sample_count, std::wstring& error_out);
        HRESULT write_audio_aac(const uint8_t* data, uint32_t size, uint32_t sample_frames, std::wstring& error_out);
        HRESULT finalize(std::wstring& error_out);

    private:
        static constexpr uint64_t k_flag_has_audio = 1ull << 0;
        static constexpr uint64_t k_flag_mf_started = 1ull << 1;
        static constexpr uint64_t k_flag_finalized = 1ull << 2;
        static constexpr uint64_t k_flag_com_initialized = 1ull << 3;
        static constexpr uint64_t k_flag_has_video_sample = 1ull << 4;
        static constexpr uint64_t k_flag_audio_passthrough = 1ull << 5;

        void shutdown();

        std::mutex write_mutex_;
        Microsoft::WRL::ComPtr<IMFSinkWriter> sink_writer_;
        std::vector<uint8_t> sps_pps_annex_b_;
        std::vector<int16_t> pcm_scratch_;
        uint64_t total_audio_frames_ = 0;
        uint64_t state_flags_ = 0;
        DWORD video_stream_index_ = 0;
        DWORD audio_stream_index_ = 0;
        DWORD com_init_thread_id_ = 0;
        uint32_t fps_num_ = 60;
        uint32_t fps_den_ = 1;
        uint32_t audio_sample_rate_ = 48000;
        uint32_t audio_channels_ = 2;
    };
}
