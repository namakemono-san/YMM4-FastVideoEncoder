#pragma once

#include "encoder_api.h"
#include "mf_muxer.h"
#include "video_encoder.h"

#include <array>
#include <cstdint>
#include <deque>
#include <string>
#include <utility>
#include <vector>
#include <wrl/client.h>
#include <d3d11_4.h>
#include <d3d12.h>
#include <d3d12video.h>

namespace fve
{
    HRESULT probe_dx12_h264_support(
        ID3D11Device* dx11_device,
        uint32_t width,
        uint32_t height,
        uint32_t fps_num,
        uint32_t fps_den,
        fve_probe_result& result,
        std::wstring& error_out);

    HRESULT probe_dx12_hevc_support(
        ID3D11Device* dx11_device,
        uint32_t width,
        uint32_t height,
        uint32_t fps_num,
        uint32_t fps_den,
        fve_probe_result& result,
        std::wstring& error_out);

    class dx12_h264_encoder final : public video_encoder
    {
    public:
        static constexpr uint32_t k_slot_count = 4;
        static constexpr uint32_t k_dpb_count = 2;

        dx12_h264_encoder() = default;
        ~dx12_h264_encoder() override;

        dx12_h264_encoder(const dx12_h264_encoder&) = delete;
        dx12_h264_encoder& operator=(const dx12_h264_encoder&) = delete;
        dx12_h264_encoder(dx12_h264_encoder&&) = delete;
        dx12_h264_encoder& operator=(dx12_h264_encoder&&) = delete;

        HRESULT initialize(const fve_encoder_config& config, std::wstring& error_out);
        HRESULT initialize_packet_mode(
            const fve_encoder_config& config,
            fve_packet_callback callback,
            void* user_data,
            std::vector<uint8_t>& out_sps_pps,
            uint32_t& out_profile_idc,
            uint32_t& out_level_idc,
            std::wstring& error_out);
        HRESULT begin_chunk(uint64_t start_frame_index, uint32_t idr_pic_id, std::wstring& error_out) override;
        HRESULT flush_chunk(std::wstring& error_out) override;
        HRESULT encode_dx11_texture(ID3D11Texture2D* texture, bool reuse_previous_input, std::wstring& error_out) override;
        HRESULT encode_bgra_buffer(const uint8_t* bgra_data, uint32_t stride, bool reuse_previous_input, std::wstring& error_out) override;
        HRESULT write_audio_float(const float* samples, uint32_t sample_count, std::wstring& error_out) override;
        HRESULT write_audio_aac(const uint8_t* data, uint32_t size, uint32_t sample_frames, std::wstring& error_out) override;
        HRESULT finalize(std::wstring& error_out) override;
        bool get_wait_stats(fve_encoder_wait_stats& out_stats) const override;

    private:
        struct frame_slot
        {
            Microsoft::WRL::ComPtr<ID3D12CommandAllocator> vp_allocator;
            Microsoft::WRL::ComPtr<ID3D12CommandAllocator> enc_allocator;
            Microsoft::WRL::ComPtr<ID3D12CommandAllocator> copy_allocator;
            Microsoft::WRL::ComPtr<ID3D12Resource> nv12_input;
            Microsoft::WRL::ComPtr<ID3D12Resource> compressed_bitstream;
            Microsoft::WRL::ComPtr<ID3D12Resource> raw_metadata;
            Microsoft::WRL::ComPtr<ID3D12Resource> resolved_metadata;
            Microsoft::WRL::ComPtr<ID3D12Resource> bitstream_readback;
            Microsoft::WRL::ComPtr<ID3D11Texture2D> shared_bgra_dx11;
            Microsoft::WRL::ComPtr<ID3D12Resource> shared_bgra_dx12;
            std::vector<std::pair<uint64_t, uint64_t>> subregion_ranges;
            uint64_t frame_index = 0;
            uint64_t shared_fence_value = 0;
            uint64_t vp_fence_value = 0;
            uint64_t enc_fence_value = 0;
            uint64_t copy_fence_value = 0;
            uint64_t copy_bytes = 0;
            uint64_t written_subregions = 0;
            bool is_idr = false;
            bool pending_encode = false;
            bool pending_copy = false;
            uint8_t reserved[5]{};
        };

        HRESULT initialize_core(
            const fve_encoder_config& config,
            std::vector<uint8_t>& out_sps_pps,
            uint32_t& out_profile_idc,
            uint32_t& out_level_idc,
            std::wstring& error_out);
        HRESULT ensure_dx11_interop(ID3D11Device* device, std::wstring& error_out);
        HRESULT submit_frame(uint32_t slot_idx, uint32_t nv12_idx, bool run_video_process, std::wstring& error_out);
        HRESULT pump_completed(std::wstring& error_out);
        HRESULT flush_next_encode(std::wstring& error_out);
        HRESULT flush_next_copy(std::wstring& error_out);
        HRESULT wait_for_slot_available(uint32_t slot_idx, std::wstring& error_out);
        static HRESULT wait_fence(ID3D12Fence* fence, HANDLE event_handle, uint64_t value, std::wstring& error_out, uint64_t* blocked_ticks = nullptr);
        void cleanup();

        mf_muxer muxer_;
        std::array<frame_slot, k_slot_count> slots_;
        std::array<uint64_t, k_slot_count> nv12_last_enc_fence_{};
        std::deque<uint32_t> encode_order_;
        std::deque<uint32_t> copy_order_;
        std::vector<uint8_t> nal_scratch_;
        std::array<Microsoft::WRL::ComPtr<ID3D12Resource>, k_dpb_count> dpb_textures_;

        Microsoft::WRL::ComPtr<ID3D12Device> device_;
        Microsoft::WRL::ComPtr<ID3D12VideoDevice3> video_device_;
        Microsoft::WRL::ComPtr<ID3D12CommandQueue> vp_queue_;
        Microsoft::WRL::ComPtr<ID3D12CommandQueue> enc_queue_;
        Microsoft::WRL::ComPtr<ID3D12CommandQueue> copy_queue_;
        Microsoft::WRL::ComPtr<ID3D12VideoProcessCommandList> vp_cmd_list_;
        Microsoft::WRL::ComPtr<ID3D12VideoEncodeCommandList2> enc_cmd_list_;
        Microsoft::WRL::ComPtr<ID3D12GraphicsCommandList> copy_cmd_list_;
        Microsoft::WRL::ComPtr<ID3D12VideoProcessor> video_processor_;
        Microsoft::WRL::ComPtr<ID3D12VideoEncoder> video_encoder_;
        Microsoft::WRL::ComPtr<ID3D12VideoEncoderHeap> video_encoder_heap_;
        Microsoft::WRL::ComPtr<ID3D12Resource> dpb_array_;
        Microsoft::WRL::ComPtr<ID3D12Fence> vp_fence_;
        Microsoft::WRL::ComPtr<ID3D12Fence> enc_fence_;
        Microsoft::WRL::ComPtr<ID3D12Fence> copy_fence_;
        Microsoft::WRL::ComPtr<ID3D11Device> dx11_device_;
        Microsoft::WRL::ComPtr<ID3D11Device5> dx11_device5_;
        Microsoft::WRL::ComPtr<ID3D11DeviceContext4> dx11_context4_;
        Microsoft::WRL::ComPtr<ID3D11Fence> dx11_fence_;
        Microsoft::WRL::ComPtr<ID3D12Fence> dx12_shared_fence_;

        D3D12_VIDEO_ENCODER_RATE_CONTROL_VBR vbr_config_{};
        D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR cbr_config_{};
        D3D12_VIDEO_ENCODER_RATE_CONTROL_VBR1 vbr1_config_{};
        D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR1 cbr1_config_{};

        fve_packet_callback packet_callback_ = nullptr;
        void* packet_user_data_ = nullptr;
        HANDLE vp_event_ = nullptr;
        HANDLE enc_event_ = nullptr;
        HANDLE copy_event_ = nullptr;
        HANDLE shared_event_ = nullptr;

        struct wait_ticks
        {
            uint64_t render = 0;
            uint64_t convert = 0;
            uint64_t encode = 0;
            uint64_t readback = 0;
            uint64_t callback = 0;
        };
        wait_ticks wait_ticks_{};

        uint64_t bitstream_buffer_size_ = 0;
        uint64_t raw_metadata_buffer_size_ = 0;
        uint64_t resolved_metadata_buffer_size_ = 0;
        uint64_t vp_fence_value_ = 0;
        uint64_t enc_fence_value_ = 0;
        uint64_t copy_fence_value_ = 0;
        uint64_t shared_fence_value_ = 0;
        uint64_t total_frames_ = 0;
        uint64_t current_frame_index_ = 0;
        size_t next_slot_ = 0;

        D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP cqp_config_{};
        D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP1 cqp1_config_{};
        D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264 h264_config_{};
        D3D12_VIDEO_ENCODER_SEQUENCE_GOP_STRUCTURE_H264 h264_gop_{};
        D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC hevc_config_{};
        D3D12_VIDEO_ENCODER_SEQUENCE_GOP_STRUCTURE_HEVC hevc_gop_{};
        LUID adapter_luid_{};
        D3D12_VIDEO_ENCODER_PROFILE_H264 h264_profile_ = D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH;
        D3D12_VIDEO_ENCODER_LEVELS_H264 h264_level_ = D3D12_VIDEO_ENCODER_LEVELS_H264_42;
        D3D12_VIDEO_ENCODER_PROFILE_HEVC hevc_profile_ = D3D12_VIDEO_ENCODER_PROFILE_HEVC_MAIN;
        D3D12_VIDEO_ENCODER_LEVEL_TIER_CONSTRAINTS_HEVC hevc_level_{
            .Level = D3D12_VIDEO_ENCODER_LEVELS_HEVC_41,
            .Tier = D3D12_VIDEO_ENCODER_TIER_HEVC_MAIN
        };
        D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE rate_control_mode_ = D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR;
        D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAGS rate_control_flags_ = D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_NONE;
        DXGI_COLOR_SPACE_TYPE nv12_color_space_ = DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709;
        uint32_t width_ = 0;
        uint32_t height_ = 0;
        uint32_t encoded_width_ = 0;
        uint32_t encoded_height_ = 0;
        uint32_t fps_num_ = 60;
        uint32_t fps_den_ = 1;
        uint32_t gop_length_ = 120;
        uint32_t max_subregions_ = 1;
        uint32_t subregion_block_pixels_size_ = 16;
        uint32_t frame_in_gop_ = 0;
        uint32_t idr_pic_id_ = 0;
        uint32_t idr_pic_id_base_ = 0;
        uint64_t chunk_start_frame_index_ = 0;
        uint32_t prev_frame_num_ = 0;
        uint32_t prev_poc_ = 0;
        int32_t last_valid_nv12_slot_ = -1;
        bool require_texture_arrays_ = false;
        bool finalized_ = false;
        bool use_rate_control_ext1_ = false;
        bool force_next_idr_ = true;
        bool is_hevc_ = false;
    };
}
