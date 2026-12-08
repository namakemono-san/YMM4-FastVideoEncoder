#include "encoder_api.h"
#include "d3d12_h264_encoder.h"
#include "mf_h264_encoder.h"
#include "h264_headers.h"
#include "hevc_headers.h"

#include <algorithm>
#include <exception>
#include <memory>
#include <new>
#include <string>

namespace
{
    thread_local std::wstring g_last_error;

    void set_last_error_text(const std::wstring& text) noexcept
    {
        try
        {
            g_last_error = text;
        }
        catch (...)
        {
        }
    }

    void clear_last_error_text() noexcept
    {
        g_last_error.clear();
    }

    template <typename Fn>
    int32_t guard_hresult(Fn&& fn) noexcept
    {
        try
        {
            return fn();
        }
        catch (const std::bad_alloc&)
        {
            set_last_error_text(L"Out of memory");
            return E_OUTOFMEMORY;
        }
        catch (const std::exception&)
        {
            set_last_error_text(L"Unhandled C++ exception");
            return E_FAIL;
        }
        catch (...)
        {
            set_last_error_text(L"Unhandled native exception");
            return E_FAIL;
        }
    }
}

extern "C" {

FVE_API int32_t fve_probe_dx12_h264(
    void* dx11_device,
    const uint32_t width,
    const uint32_t height,
    const uint32_t fps_num,
    const uint32_t fps_den,
    fve_probe_result* out_result)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!out_result)
        {
            set_last_error_text(L"out_result is null");
            return E_POINTER;
        }

        std::wstring error;
        const HRESULT hr = fve::probe_dx12_h264_support(
            static_cast<ID3D11Device*>(dx11_device),
            width,
            height,
            fps_num,
            fps_den,
            *out_result,
            error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_probe_dx12_hevc(
    void* dx11_device,
    const uint32_t width,
    const uint32_t height,
    const uint32_t fps_num,
    const uint32_t fps_den,
    fve_probe_result* out_result)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!out_result)
        {
            set_last_error_text(L"out_result is null");
            return E_POINTER;
        }

        std::wstring error;
        const HRESULT hr = fve::probe_dx12_hevc_support(
            static_cast<ID3D11Device*>(dx11_device),
            width,
            height,
            fps_num,
            fps_den,
            *out_result,
            error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_create_dx12_h264_encoder(
    const fve_encoder_config* config,
    void** out_handle)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!config || !out_handle)
        {
            set_last_error_text(L"config or out_handle is null");
            return E_POINTER;
        }

        *out_handle = nullptr;
        auto encoder = std::make_unique<fve::dx12_h264_encoder>();
        std::wstring error;
        if (const HRESULT hr = encoder->initialize(*config, error); FAILED(hr))
        {
            set_last_error_text(error);
            return hr;
        }

        *out_handle = static_cast<fve::video_encoder*>(encoder.release());
        return S_OK;
    });
}

FVE_API int32_t fve_encode_dx11_texture(
    void* handle,
    void* dx11_texture,
    const int32_t reuse_previous_input)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!handle)
        {
            set_last_error_text(L"encoder handle is null");
            return E_INVALIDARG;
        }

        auto* encoder = static_cast<fve::video_encoder*>(handle);
        std::wstring error;
        const HRESULT hr = encoder->encode_dx11_texture(
            static_cast<ID3D11Texture2D*>(dx11_texture),
            reuse_previous_input != 0,
            error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_encode_bgra_buffer(
    void* handle,
    const uint8_t* bgra_data,
    const uint32_t stride,
    const int32_t reuse_previous_input)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!handle)
        {
            set_last_error_text(L"encoder handle is null");
            return E_INVALIDARG;
        }

        auto* encoder = static_cast<fve::video_encoder*>(handle);
        std::wstring error;
        const HRESULT hr = encoder->encode_bgra_buffer(
            bgra_data,
            stride,
            reuse_previous_input != 0,
            error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_write_audio_float(
    void* handle,
    const float* samples,
    const uint32_t sample_count)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!handle)
        {
            set_last_error_text(L"encoder handle is null");
            return E_INVALIDARG;
        }

        auto* encoder = static_cast<fve::video_encoder*>(handle);
        std::wstring error;
        const HRESULT hr = encoder->write_audio_float(samples, sample_count, error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_write_audio_aac(
    void* handle,
    const uint8_t* data,
    const uint32_t size,
    const uint32_t sample_frames)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!handle)
        {
            set_last_error_text(L"encoder handle is null");
            return E_INVALIDARG;
        }

        auto* encoder = static_cast<fve::video_encoder*>(handle);
        std::wstring error;
        const HRESULT hr = encoder->write_audio_aac(data, size, sample_frames, error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_finalize_encoder(void* handle)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!handle)
        {
            set_last_error_text(L"encoder handle is null");
            return E_INVALIDARG;
        }

        auto* encoder = static_cast<fve::video_encoder*>(handle);
        std::wstring error;
        const HRESULT hr = encoder->finalize(error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API void fve_destroy_encoder(void* handle)
{
    try
    {
        delete static_cast<fve::video_encoder*>(handle);
    }
    catch (...)
    {
    }
}

FVE_API int32_t fve_create_dx12_h264_packet_encoder(
    const fve_encoder_config* config,
    const fve_packet_callback callback,
    void* user_data,
    uint8_t* out_sps_pps,
    const uint32_t sps_pps_capacity,
    uint32_t* out_sps_pps_size,
    uint32_t* out_profile_idc,
    uint32_t* out_level_idc,
    void** out_handle)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!config || !callback || !out_handle)
        {
            set_last_error_text(L"config, callback, or out_handle is null");
            return E_POINTER;
        }

        *out_handle = nullptr;
        auto encoder = std::make_unique<fve::dx12_h264_encoder>();
        std::vector<uint8_t> sps_pps;
        uint32_t profile_idc = 100;
        uint32_t level_idc = 42;
        std::wstring error;
        if (const HRESULT hr = encoder->initialize_packet_mode(*config, callback, user_data, sps_pps, profile_idc, level_idc, error); FAILED(hr))
        {
            set_last_error_text(error);
            return hr;
        }

        if (out_sps_pps_size)
            *out_sps_pps_size = static_cast<uint32_t>(sps_pps.size());
        if (out_profile_idc)
            *out_profile_idc = profile_idc;
        if (out_level_idc)
            *out_level_idc = level_idc;
        if (out_sps_pps && !sps_pps.empty())
        {
            if (sps_pps.size() > sps_pps_capacity)
            {
                set_last_error_text(L"SPS/PPS output buffer capacity is too small");
                return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
            }
            std::memcpy(out_sps_pps, sps_pps.data(), sps_pps.size());
        }

        *out_handle = static_cast<fve::video_encoder*>(encoder.release());
        return S_OK;
    });
}

FVE_API int32_t fve_begin_chunk(
    void* handle,
    const uint64_t start_frame_index,
    const uint32_t idr_pic_id)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!handle)
        {
            set_last_error_text(L"encoder handle is null");
            return E_INVALIDARG;
        }

        auto* encoder = static_cast<fve::video_encoder*>(handle);
        std::wstring error;
        const HRESULT hr = encoder->begin_chunk(start_frame_index, idr_pic_id, error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_flush_chunk(void* handle)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!handle)
        {
            set_last_error_text(L"encoder handle is null");
            return E_INVALIDARG;
        }

        auto* encoder = static_cast<fve::video_encoder*>(handle);
        std::wstring error;
        const HRESULT hr = encoder->flush_chunk(error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_get_encoder_wait_stats(void* handle, fve_encoder_wait_stats* out_stats)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!handle || !out_stats)
        {
            set_last_error_text(L"encoder handle or output is null");
            return E_INVALIDARG;
        }

        *out_stats = {};
        const auto* encoder = static_cast<const fve::video_encoder*>(handle);
        return encoder->get_wait_stats(*out_stats) ? S_OK : E_NOTIMPL;
    });
}

FVE_API int32_t fve_create_mp4_muxer(
    const fve_encoder_config* config,
    const uint8_t* sps_pps,
    const uint32_t sps_pps_size,
    const uint32_t profile_idc,
    const uint32_t level_idc,
    void** out_muxer)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!config || !config->output_path || !out_muxer)
        {
            set_last_error_text(L"config, output_path, or out_muxer is null");
            return E_POINTER;
        }

        *out_muxer = nullptr;
        auto muxer = std::make_unique<fve::mf_muxer>();
        fve::mf_muxer_config mux_config{
            .output_path = config->output_path,
            .sps_pps_annex_b = {},
            .video_bitrate = config->target_bitrate > 0 ? config->target_bitrate : 12000000ull,
            .width = config->width,
            .height = config->height,
            .fps_num = config->fps_num > 0 ? config->fps_num : 60u,
            .fps_den = config->fps_den > 0 ? config->fps_den : 1u,
            .profile_idc = profile_idc,
            .level_idc = level_idc,
            .audio_sample_rate = config->audio_sample_rate,
            .audio_channels = config->audio_channels,
            .audio_bitrate = config->audio_bitrate,
            .audio_passthrough = (config->flags & fve_flag_audio_aac_passthrough) != 0 ? 1u : 0u,
            .is_hevc = (config->flags & fve_flag_codec_hevc) != 0 ? 1u : 0u
        };
        if (sps_pps && sps_pps_size > 0)
            mux_config.sps_pps_annex_b.assign(sps_pps, sps_pps + sps_pps_size);

        std::wstring error;
        if (const HRESULT hr = muxer->initialize(mux_config, error); FAILED(hr))
        {
            set_last_error_text(error);
            return hr;
        }

        *out_muxer = muxer.release();
        return S_OK;
    });
}

FVE_API int32_t fve_muxer_write_video_packet(
    void* muxer,
    const uint8_t* data,
    const uint32_t size,
    const uint64_t frame_index,
    const int32_t is_idr)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!muxer)
        {
            set_last_error_text(L"muxer handle is null");
            return E_INVALIDARG;
        }

        auto* instance = static_cast<fve::mf_muxer*>(muxer);
        std::wstring error;
        const HRESULT hr = instance->write_video_frame(data, size, frame_index, is_idr != 0, error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_muxer_write_audio_float(
    void* muxer,
    const float* samples,
    const uint32_t sample_count)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!muxer)
        {
            set_last_error_text(L"muxer handle is null");
            return E_INVALIDARG;
        }

        auto* instance = static_cast<fve::mf_muxer*>(muxer);
        std::wstring error;
        const HRESULT hr = instance->write_audio_float(samples, sample_count, error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_muxer_write_audio_aac(
    void* muxer,
    const uint8_t* data,
    const uint32_t size,
    const uint32_t sample_frames)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!muxer)
        {
            set_last_error_text(L"muxer handle is null");
            return E_INVALIDARG;
        }

        auto* instance = static_cast<fve::mf_muxer*>(muxer);
        std::wstring error;
        const HRESULT hr = instance->write_audio_aac(data, size, sample_frames, error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_muxer_finalize(void* muxer)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!muxer)
        {
            set_last_error_text(L"muxer handle is null");
            return E_INVALIDARG;
        }

        auto* instance = static_cast<fve::mf_muxer*>(muxer);
        std::wstring error;
        const HRESULT hr = instance->finalize(error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API void fve_destroy_mp4_muxer(void* muxer)
{
    try
    {
        delete static_cast<fve::mf_muxer*>(muxer);
    }
    catch (...)
    {
    }
}

FVE_API int32_t fve_probe_mf_h264(
    void* dx11_device,
    const uint32_t width,
    const uint32_t height,
    const uint32_t fps_num,
    const uint32_t fps_den,
    const uint32_t max_sessions,
    fve_mf_probe_result* out_result)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!out_result)
        {
            set_last_error_text(L"out_result is null");
            return E_POINTER;
        }

        std::wstring error;
        const HRESULT hr = fve::probe_mf_h264_support(
            static_cast<ID3D11Device*>(dx11_device),
            width,
            height,
            fps_num,
            fps_den,
            max_sessions,
            *out_result,
            error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_probe_mf_hevc(
    void* dx11_device,
    const uint32_t width,
    const uint32_t height,
    const uint32_t fps_num,
    const uint32_t fps_den,
    const uint32_t max_sessions,
    fve_mf_probe_result* out_result)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!out_result)
        {
            set_last_error_text(L"out_result is null");
            return E_POINTER;
        }

        std::wstring error;
        const HRESULT hr = fve::probe_mf_hevc_support(
            static_cast<ID3D11Device*>(dx11_device),
            width,
            height,
            fps_num,
            fps_den,
            max_sessions,
            *out_result,
            error);
        if (FAILED(hr))
            set_last_error_text(error);
        return hr;
    });
}

FVE_API int32_t fve_create_mf_h264_encoder(
    const fve_encoder_config* config,
    void** out_handle)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!config || !out_handle)
        {
            set_last_error_text(L"config or out_handle is null");
            return E_POINTER;
        }

        *out_handle = nullptr;
        auto encoder = std::make_unique<fve::mf_h264_encoder>();
        std::wstring error;
        if (const HRESULT hr = encoder->initialize(*config, error); FAILED(hr))
        {
            set_last_error_text(error);
            return hr;
        }

        *out_handle = static_cast<fve::video_encoder*>(encoder.release());
        return S_OK;
    });
}

FVE_API int32_t fve_create_mf_h264_packet_encoder(
    const fve_encoder_config* config,
    const fve_packet_callback callback,
    void* user_data,
    uint8_t* out_sps_pps,
    const uint32_t sps_pps_capacity,
    uint32_t* out_sps_pps_size,
    uint32_t* out_profile_idc,
    uint32_t* out_level_idc,
    void** out_handle)
{
    return guard_hresult([&]() -> int32_t {
        clear_last_error_text();
        if (!config || !callback || !out_handle)
        {
            set_last_error_text(L"config, callback, or out_handle is null");
            return E_POINTER;
        }

        *out_handle = nullptr;
        auto encoder = std::make_unique<fve::mf_h264_encoder>();
        std::vector<uint8_t> sps_pps;
        uint32_t profile_idc = 100;
        uint32_t level_idc = 42;
        std::wstring error;
        if (const HRESULT hr = encoder->initialize_packet_mode(*config, callback, user_data, sps_pps, profile_idc, level_idc, error); FAILED(hr))
        {
            set_last_error_text(error);
            return hr;
        }

        if (out_sps_pps_size)
            *out_sps_pps_size = static_cast<uint32_t>(sps_pps.size());
        if (out_profile_idc)
            *out_profile_idc = profile_idc;
        if (out_level_idc)
            *out_level_idc = level_idc;
        if (out_sps_pps && !sps_pps.empty())
        {
            if (sps_pps.size() > sps_pps_capacity)
            {
                set_last_error_text(L"SPS/PPS output buffer capacity is too small");
                return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
            }
            std::memcpy(out_sps_pps, sps_pps.data(), sps_pps.size());
        }

        *out_handle = static_cast<fve::video_encoder*>(encoder.release());
        return S_OK;
    });
}

FVE_API uint32_t fve_enum_adapter_names(wchar_t* buffer, const uint32_t buffer_chars)
{
    try
    {
        std::wstring names;
        fve::enum_adapter_names(names);
        if (!buffer || buffer_chars == 0)
            return static_cast<uint32_t>(names.size());

        const size_t copy_count = std::min<size_t>(names.size(), buffer_chars - 1);
        if (copy_count > 0)
            std::wmemcpy(buffer, names.data(), copy_count);
        buffer[copy_count] = L'\0';
        return static_cast<uint32_t>(copy_count);
    }
    catch (...)
    {
        return 0u;
    }
}

FVE_API uint32_t fve_get_last_error_message(wchar_t* buffer, const uint32_t buffer_chars)
{
    if (!buffer || buffer_chars == 0)
        return static_cast<uint32_t>(g_last_error.size());

    const size_t copy_count = std::min<size_t>(g_last_error.size(), buffer_chars - 1);
    if (copy_count > 0)
        std::wmemcpy(buffer, g_last_error.data(), copy_count);
    buffer[copy_count] = L'\0';
    return static_cast<uint32_t>(copy_count);
}

FVE_API uint32_t fve_build_h264_headers(
    const uint32_t width,
    const uint32_t height,
    const uint32_t fps_num,
    const uint32_t fps_den,
    const uint32_t profile_idc,
    const uint32_t level_idc,
    const int32_t cabac,
    const int32_t enable_transform_block,
    const uint32_t log2_max_frame_num_minus4,
    const uint32_t log2_max_pic_order_cnt_lsb_minus4,
    uint8_t* buffer,
    const uint32_t buffer_bytes)
{
    try
    {
        const fve::h264_header_params params{
            .width = width,
            .height = height,
            .fps_num = fps_num,
            .fps_den = fps_den,
            .profile_idc = profile_idc,
            .level_idc = level_idc,
            .log2_max_frame_num_minus4 = log2_max_frame_num_minus4,
            .log2_max_pic_order_cnt_lsb_minus4 = log2_max_pic_order_cnt_lsb_minus4,
            .max_num_ref_frames = 1,
            .cabac = cabac != 0,
            .enable_transform_block = enable_transform_block != 0,
            .constrained_intra_pred = false,
            .reserved = 0
        };

        const auto bytes = fve::build_h264_sps_pps_annex_b(params);
        if (buffer && buffer_bytes > 0)
        {
            const size_t to_copy = std::min<size_t>(bytes.size(), buffer_bytes);
            std::memcpy(buffer, bytes.data(), to_copy);
        }
        return static_cast<uint32_t>(bytes.size());
    }
    catch (...)
    {
        return 0u;
    }
}

FVE_API uint32_t fve_build_hevc_headers(
    const uint32_t width,
    const uint32_t height,
    const uint32_t encoded_width,
    const uint32_t encoded_height,
    const uint32_t fps_num,
    const uint32_t fps_den,
    const uint32_t profile_idc,
    const uint32_t tier_flag,
    const uint32_t level_idc,
    const uint32_t min_cu_size_enum,
    const uint32_t max_cu_size_enum,
    const uint32_t min_tu_size_enum,
    const uint32_t max_tu_size_enum,
    const uint32_t max_transform_hierarchy_depth_inter,
    const uint32_t max_transform_hierarchy_depth_intra,
    const uint32_t log2_max_pic_order_cnt_lsb_minus4,
    const int32_t amp_enabled,
    const int32_t sao_enabled,
    const int32_t transform_skip_enabled,
    const int32_t constrained_intra_pred,
    const int32_t strong_intra_smoothing_enabled,
    const int32_t loop_filter_across_slices_disabled,
    const int32_t cu_qp_delta_enabled,
    uint8_t* buffer,
    const uint32_t buffer_bytes)
{
    try
    {
        const fve::hevc_header_params params{
            .width = width,
            .height = height,
            .encoded_width = encoded_width,
            .encoded_height = encoded_height,
            .fps_num = fps_num,
            .fps_den = fps_den,
            .profile_idc = profile_idc,
            .tier_flag = tier_flag,
            .level_idc = level_idc,
            .min_cu_size_enum = min_cu_size_enum,
            .max_cu_size_enum = max_cu_size_enum,
            .min_tu_size_enum = min_tu_size_enum,
            .max_tu_size_enum = max_tu_size_enum,
            .max_transform_hierarchy_depth_inter = max_transform_hierarchy_depth_inter,
            .max_transform_hierarchy_depth_intra = max_transform_hierarchy_depth_intra,
            .log2_max_pic_order_cnt_lsb_minus4 = log2_max_pic_order_cnt_lsb_minus4,
            .amp_enabled = amp_enabled != 0,
            .sao_enabled = sao_enabled != 0,
            .transform_skip_enabled = transform_skip_enabled != 0,
            .constrained_intra_pred = constrained_intra_pred != 0,
            .strong_intra_smoothing_enabled = strong_intra_smoothing_enabled != 0,
            .loop_filter_across_slices_disabled = loop_filter_across_slices_disabled != 0,
            .cu_qp_delta_enabled = cu_qp_delta_enabled != 0,
            .reserved = 0
        };

        const auto bytes = fve::build_hevc_vps_sps_pps_annex_b(params);
        if (buffer && buffer_bytes > 0)
        {
            const size_t to_copy = std::min<size_t>(bytes.size(), buffer_bytes);
            std::memcpy(buffer, bytes.data(), to_copy);
        }
        return static_cast<uint32_t>(bytes.size());
    }
    catch (...)
    {
        return 0u;
    }
}

}
