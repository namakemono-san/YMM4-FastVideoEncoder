#pragma once

#include <cstdint>

#ifdef YMM4FVE_NATIVE_EXPORTS
#define FVE_API __declspec(dllexport)
#else
#define FVE_API __declspec(dllimport)
#endif

extern "C" {

struct fve_encoder_config
{
    uint64_t target_bitrate;
    uint64_t peak_bitrate;
    void* dx11_device;
    const wchar_t* output_path;
    uint32_t width;
    uint32_t height;
    uint32_t fps_num;
    uint32_t fps_den;
    uint32_t audio_sample_rate;
    uint32_t audio_channels;
    uint32_t audio_bitrate;
    uint32_t gop_length;
    uint32_t qp;
    uint32_t flags;
};

static constexpr uint32_t fve_rc_mode_mask = 0xFFu;
static constexpr uint32_t fve_rc_mode_vbr = 0u;
static constexpr uint32_t fve_rc_mode_cbr = 1u;
static constexpr uint32_t fve_rc_mode_cqp = 2u;
static constexpr uint32_t fve_flag_audio_aac_passthrough = 1u << 8;
static constexpr uint32_t fve_flag_codec_hevc = 1u << 9;

struct fve_probe_result
{
    int32_t supported;
    int32_t hresult;
    uint32_t validation_flags;
    uint32_t support_flags;
    uint32_t max_dpb_capacity;
    wchar_t adapter_name[128];
};

struct fve_mf_probe_result
{
    int32_t supported;
    int32_t hresult;
    uint32_t max_sessions;
    uint32_t reserved;
    wchar_t adapter_name[128];
    wchar_t encoder_name[128];
};

struct fve_encoder_wait_stats
{
    uint64_t render_wait_us;
    uint64_t convert_wait_us;
    uint64_t encode_wait_us;
    uint64_t readback_wait_us;
    uint64_t callback_us;
};

using fve_packet_callback = void(__cdecl*)(
    void* user_data,
    uint64_t frame_index,
    int32_t is_idr,
    const uint8_t* data,
    uint32_t size);

FVE_API int32_t fve_probe_dx12_h264(
    void* dx11_device,
    uint32_t width,
    uint32_t height,
    uint32_t fps_num,
    uint32_t fps_den,
    fve_probe_result* out_result);

FVE_API int32_t fve_probe_dx12_hevc(
    void* dx11_device,
    uint32_t width,
    uint32_t height,
    uint32_t fps_num,
    uint32_t fps_den,
    fve_probe_result* out_result);

FVE_API int32_t fve_create_dx12_h264_encoder(
    const fve_encoder_config* config,
    void** out_handle);

FVE_API int32_t fve_encode_dx11_texture(
    void* handle,
    void* dx11_texture,
    int32_t reuse_previous_input);

FVE_API int32_t fve_encode_bgra_buffer(
    void* handle,
    const uint8_t* bgra_data,
    uint32_t stride,
    int32_t reuse_previous_input);

FVE_API int32_t fve_write_audio_float(
    void* handle,
    const float* samples,
    uint32_t sample_count);

FVE_API int32_t fve_write_audio_aac(
    void* handle,
    const uint8_t* data,
    uint32_t size,
    uint32_t sample_frames);

FVE_API int32_t fve_finalize_encoder(void* handle);

FVE_API void fve_destroy_encoder(void* handle);

FVE_API int32_t fve_create_dx12_h264_packet_encoder(
    const fve_encoder_config* config,
    fve_packet_callback callback,
    void* user_data,
    uint8_t* out_sps_pps,
    uint32_t sps_pps_capacity,
    uint32_t* out_sps_pps_size,
    uint32_t* out_profile_idc,
    uint32_t* out_level_idc,
    void** out_handle);

FVE_API int32_t fve_begin_chunk(
    void* handle,
    uint64_t start_frame_index,
    uint32_t idr_pic_id);

FVE_API int32_t fve_flush_chunk(void* handle);

FVE_API int32_t fve_get_encoder_wait_stats(void* handle, fve_encoder_wait_stats* out_stats);

FVE_API int32_t fve_create_mp4_muxer(
    const fve_encoder_config* config,
    const uint8_t* sps_pps,
    uint32_t sps_pps_size,
    uint32_t profile_idc,
    uint32_t level_idc,
    void** out_muxer);

FVE_API int32_t fve_muxer_write_video_packet(
    void* muxer,
    const uint8_t* data,
    uint32_t size,
    uint64_t frame_index,
    int32_t is_idr);

FVE_API int32_t fve_muxer_write_audio_float(
    void* muxer,
    const float* samples,
    uint32_t sample_count);

FVE_API int32_t fve_muxer_write_audio_aac(
    void* muxer,
    const uint8_t* data,
    uint32_t size,
    uint32_t sample_frames);

FVE_API int32_t fve_muxer_finalize(void* muxer);

FVE_API void fve_destroy_mp4_muxer(void* muxer);

FVE_API int32_t fve_probe_mf_h264(
    void* dx11_device,
    uint32_t width,
    uint32_t height,
    uint32_t fps_num,
    uint32_t fps_den,
    uint32_t max_sessions,
    fve_mf_probe_result* out_result);

FVE_API int32_t fve_probe_mf_hevc(
    void* dx11_device,
    uint32_t width,
    uint32_t height,
    uint32_t fps_num,
    uint32_t fps_den,
    uint32_t max_sessions,
    fve_mf_probe_result* out_result);

FVE_API int32_t fve_create_mf_h264_encoder(
    const fve_encoder_config* config,
    void** out_handle);

FVE_API int32_t fve_create_mf_h264_packet_encoder(
    const fve_encoder_config* config,
    fve_packet_callback callback,
    void* user_data,
    uint8_t* out_sps_pps,
    uint32_t sps_pps_capacity,
    uint32_t* out_sps_pps_size,
    uint32_t* out_profile_idc,
    uint32_t* out_level_idc,
    void** out_handle);

FVE_API uint32_t fve_enum_adapter_names(wchar_t* buffer, uint32_t buffer_chars);

FVE_API uint32_t fve_get_last_error_message(wchar_t* buffer, uint32_t buffer_chars);

FVE_API uint32_t fve_build_h264_headers(
    uint32_t width,
    uint32_t height,
    uint32_t fps_num,
    uint32_t fps_den,
    uint32_t profile_idc,
    uint32_t level_idc,
    int32_t cabac,
    int32_t enable_transform_block,
    uint32_t log2_max_frame_num_minus4,
    uint32_t log2_max_pic_order_cnt_lsb_minus4,
    uint8_t* buffer,
    uint32_t buffer_bytes);

FVE_API uint32_t fve_build_hevc_headers(
    uint32_t width,
    uint32_t height,
    uint32_t encoded_width,
    uint32_t encoded_height,
    uint32_t fps_num,
    uint32_t fps_den,
    uint32_t profile_idc,
    uint32_t tier_flag,
    uint32_t level_idc,
    uint32_t min_cu_size_enum,
    uint32_t max_cu_size_enum,
    uint32_t min_tu_size_enum,
    uint32_t max_tu_size_enum,
    uint32_t max_transform_hierarchy_depth_inter,
    uint32_t max_transform_hierarchy_depth_intra,
    uint32_t log2_max_pic_order_cnt_lsb_minus4,
    int32_t amp_enabled,
    int32_t sao_enabled,
    int32_t transform_skip_enabled,
    int32_t constrained_intra_pred,
    int32_t strong_intra_smoothing_enabled,
    int32_t loop_filter_across_slices_disabled,
    int32_t cu_qp_delta_enabled,
    uint8_t* buffer,
    uint32_t buffer_bytes);

}
