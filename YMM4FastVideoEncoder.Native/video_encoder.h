#pragma once

#include <cstdint>
#include <string>
#include <windows.h>
#include <d3d11.h>

#include "encoder_api.h"

namespace fve
{
    class video_encoder
    {
    public:
        video_encoder() = default;
        virtual ~video_encoder() = default;

        video_encoder(const video_encoder&) = delete;
        video_encoder& operator=(const video_encoder&) = delete;
        video_encoder(video_encoder&&) = delete;
        video_encoder& operator=(video_encoder&&) = delete;

        virtual HRESULT begin_chunk(uint64_t start_frame_index, uint32_t idr_pic_id, std::wstring& error_out) = 0;
        virtual HRESULT flush_chunk(std::wstring& error_out) = 0;
        virtual HRESULT encode_dx11_texture(ID3D11Texture2D* texture, bool reuse_previous_input, std::wstring& error_out) = 0;
        virtual HRESULT encode_bgra_buffer(const uint8_t* bgra_data, uint32_t stride, bool reuse_previous_input, std::wstring& error_out) = 0;
        virtual HRESULT write_audio_float(const float* samples, uint32_t sample_count, std::wstring& error_out) = 0;
        virtual HRESULT write_audio_aac(const uint8_t* data, uint32_t size, uint32_t sample_frames, std::wstring& error_out) = 0;
        virtual HRESULT finalize(std::wstring& error_out) = 0;
        virtual bool get_wait_stats(fve_encoder_wait_stats& out_stats) const
        {
            static_cast<void>(out_stats);
            return false;
        }
    };
}
