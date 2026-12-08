#include "d3d12_h264_encoder.h"
#include "h264_headers.h"
#include "hevc_headers.h"

#include <algorithm>
#include <dxgi1_4.h>
#include <format>

namespace fve
{
    namespace
    {
        std::wstring format_hr(const wchar_t* step, const HRESULT hr)
        {
            return std::format(L"{} failed (0x{:08X})", step, static_cast<unsigned int>(hr));
        }

        uint64_t align_up(const uint64_t value, const uint64_t alignment) noexcept
        {
            if (alignment <= 1)
                return value;
            return value + alignment - 1 & ~(alignment - 1);
        }

        uint32_t level_enum_to_idc(const D3D12_VIDEO_ENCODER_LEVELS_H264 level) noexcept
        {
            switch (level)
            {
            case D3D12_VIDEO_ENCODER_LEVELS_H264_1: return 10;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_1b:
            case D3D12_VIDEO_ENCODER_LEVELS_H264_11: return 11;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_12: return 12;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_13: return 13;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_2: return 20;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_21: return 21;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_22: return 22;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_3: return 30;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_31: return 31;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_32: return 32;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_4: return 40;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_41: return 41;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_42: return 42;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_5: return 50;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_51: return 51;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_52: return 52;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_6: return 60;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_61: return 61;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_62: return 62;
            }
            return 42;
        }

        uint32_t profile_enum_to_idc(const D3D12_VIDEO_ENCODER_PROFILE_H264 profile) noexcept
        {
            switch (profile)
            {
            case D3D12_VIDEO_ENCODER_PROFILE_H264_MAIN: return 77;
            case D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH: return 100;
            case D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH_10: return 110;
            }
            return 100;
        }

        uint32_t hevc_level_enum_to_idc(const D3D12_VIDEO_ENCODER_LEVELS_HEVC level) noexcept
        {
            switch (level)
            {
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_1: return 30;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_2: return 60;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_21: return 63;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_3: return 90;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_31: return 93;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_4: return 120;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_41: return 123;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_5: return 150;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_51: return 153;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_52: return 156;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_6: return 180;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_61: return 183;
            case D3D12_VIDEO_ENCODER_LEVELS_HEVC_62: return 186;
            }
            return 123;
        }

        uint32_t hevc_profile_enum_to_idc(const D3D12_VIDEO_ENCODER_PROFILE_HEVC profile) noexcept
        {
            switch (profile)
            {
            case D3D12_VIDEO_ENCODER_PROFILE_HEVC_MAIN: return 1;
            case D3D12_VIDEO_ENCODER_PROFILE_HEVC_MAIN10: return 2;
            default: return 1;
            }
        }

        D3D12_HEAP_PROPERTIES make_heap_props(const D3D12_HEAP_TYPE type) noexcept
        {
            return D3D12_HEAP_PROPERTIES{
                .Type = type,
                .CPUPageProperty = D3D12_CPU_PAGE_PROPERTY_UNKNOWN,
                .MemoryPoolPreference = D3D12_MEMORY_POOL_UNKNOWN,
                .CreationNodeMask = 1,
                .VisibleNodeMask = 1
            };
        }

        D3D12_RESOURCE_DESC make_buffer_desc(const uint64_t size) noexcept
        {
            return D3D12_RESOURCE_DESC{
                .Dimension = D3D12_RESOURCE_DIMENSION_BUFFER,
                .Alignment = 0,
                .Width = size,
                .Height = 1,
                .DepthOrArraySize = 1,
                .MipLevels = 1,
                .Format = DXGI_FORMAT_UNKNOWN,
                .SampleDesc = {.Count = 1, .Quality = 0},
                .Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
                .Flags = D3D12_RESOURCE_FLAG_NONE
            };
        }

        D3D12_RESOURCE_DESC make_texture_desc(
            const DXGI_FORMAT format,
            const uint32_t width,
            const uint32_t height,
            const uint16_t array_size,
            const D3D12_RESOURCE_FLAGS flags) noexcept
        {
            return D3D12_RESOURCE_DESC{
                .Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D,
                .Alignment = 0,
                .Width = width,
                .Height = height,
                .DepthOrArraySize = array_size,
                .MipLevels = 1,
                .Format = format,
                .SampleDesc = {.Count = 1, .Quality = 0},
                .Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN,
                .Flags = flags
            };
        }

        D3D12_RESOURCE_BARRIER make_transition(
            ID3D12Resource* resource,
            const uint32_t subresource,
            const D3D12_RESOURCE_STATES before,
            const D3D12_RESOURCE_STATES after) noexcept
        {
            return D3D12_RESOURCE_BARRIER{
                .Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
                .Flags = D3D12_RESOURCE_BARRIER_FLAG_NONE,
                .Transition = {
                    .pResource = resource,
                    .Subresource = subresource,
                    .StateBefore = before,
                    .StateAfter = after
                }
            };
        }

        HRESULT resolve_adapter_and_create_dx12(
            ID3D11Device* dx11_device,
            const D3D12_VIDEO_ENCODER_CODEC preferred_codec,
            Microsoft::WRL::ComPtr<IDXGIAdapter1>& adapter_out,
            Microsoft::WRL::ComPtr<ID3D12Device>& device_out,
            Microsoft::WRL::ComPtr<ID3D12VideoDevice3>& video_device_out,
            LUID& luid_out,
            std::wstring& adapter_name_out,
            std::wstring& error_out)
        {
            Microsoft::WRL::ComPtr<IDXGIFactory4> factory;
            HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateDXGIFactory1", hr);
                return hr;
            }

            if (dx11_device)
            {
                Microsoft::WRL::ComPtr<IDXGIDevice> dxgi_device;
                hr = dx11_device->QueryInterface(IID_PPV_ARGS(&dxgi_device));
                if (FAILED(hr))
                {
                    error_out = format_hr(L"ID3D11Device::QueryInterface(IDXGIDevice)", hr);
                    return hr;
                }

                Microsoft::WRL::ComPtr<IDXGIAdapter> dxgi_adapter;
                hr = dxgi_device->GetAdapter(&dxgi_adapter);
                if (FAILED(hr))
                {
                    error_out = format_hr(L"IDXGIDevice::GetAdapter", hr);
                    return hr;
                }

                DXGI_ADAPTER_DESC desc{};
                hr = dxgi_adapter->GetDesc(&desc);
                if (FAILED(hr))
                {
                    error_out = format_hr(L"IDXGIAdapter::GetDesc", hr);
                    return hr;
                }

                luid_out = desc.AdapterLuid;
                adapter_name_out = desc.Description;
                hr = factory->EnumAdapterByLuid(luid_out, IID_PPV_ARGS(&adapter_out));
                if (FAILED(hr))
                {
                    error_out = format_hr(L"EnumAdapterByLuid", hr);
                    return hr;
                }
            }
            else
            {
                HRESULT last_hr = DXGI_ERROR_NOT_FOUND;
                for (UINT i = 0;; ++i)
                {
                    Microsoft::WRL::ComPtr<IDXGIAdapter1> candidate_adapter;
                    if (factory->EnumAdapters1(i, &candidate_adapter) == DXGI_ERROR_NOT_FOUND)
                        break;

                    DXGI_ADAPTER_DESC1 desc{};
                    if (FAILED(candidate_adapter->GetDesc1(&desc)) || (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                        continue;

                    Microsoft::WRL::ComPtr<ID3D12Device> candidate_device;
                    hr = D3D12CreateDevice(candidate_adapter.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&candidate_device));
                    if (FAILED(hr))
                    {
                        last_hr = hr;
                        continue;
                    }

                    Microsoft::WRL::ComPtr<ID3D12VideoDevice3> candidate_video;
                    hr = candidate_device.As(&candidate_video);
                    if (FAILED(hr))
                    {
                        last_hr = hr;
                        continue;
                    }

                    D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC codec_feat{};
                    codec_feat.Codec = preferred_codec;
                    if (SUCCEEDED(candidate_video->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_CODEC, &codec_feat, sizeof(codec_feat)))
                        && codec_feat.IsSupported)
                    {
                        adapter_out = std::move(candidate_adapter);
                        device_out = std::move(candidate_device);
                        video_device_out = std::move(candidate_video);
                        luid_out = desc.AdapterLuid;
                        adapter_name_out = desc.Description;
                        return S_OK;
                    }

                    if (!adapter_out)
                    {
                        adapter_out = std::move(candidate_adapter);
                        device_out = std::move(candidate_device);
                        video_device_out = std::move(candidate_video);
                        luid_out = desc.AdapterLuid;
                        adapter_name_out = desc.Description;
                    }
                }

                if (adapter_out && device_out && video_device_out)
                    return S_OK;

                error_out = L"No hardware DXGI adapter supporting D3D12 video was found";
                return FAILED(last_hr) ? last_hr : DXGI_ERROR_NOT_FOUND;
            }

            hr = D3D12CreateDevice(adapter_out.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device_out));
            if (FAILED(hr))
            {
                error_out = format_hr(L"D3D12CreateDevice", hr);
                return hr;
            }

            hr = device_out.As(&video_device_out);
            if (FAILED(hr))
            {
                error_out = format_hr(L"QueryInterface(ID3D12VideoDevice3)", hr);
                return hr;
            }

            return S_OK;
        }

        struct scoped_unmap
        {
            ID3D12Resource* resource = nullptr;

            ~scoped_unmap()
            {
                if (resource)
                {
                    constexpr D3D12_RANGE empty_write{ .Begin = 0, .End = 0 };
                    resource->Unmap(0, &empty_write);
                }
            }
        };

        struct negotiated_encoder_caps
        {
            D3D12_VIDEO_ENCODER_RATE_CONTROL_VBR vbr{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR cbr{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_VBR1 vbr1{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR1 cbr1{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP cqp{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP1 cqp1{};
            D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264 codec_config{};
            D3D12_VIDEO_ENCODER_SEQUENCE_GOP_STRUCTURE_H264 gop{};
            D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC hevc_config{};
            D3D12_VIDEO_ENCODER_SEQUENCE_GOP_STRUCTURE_HEVC hevc_gop{};
            D3D12_VIDEO_ENCODER_PROFILE_H264 profile = D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH;
            D3D12_VIDEO_ENCODER_LEVELS_H264 level = D3D12_VIDEO_ENCODER_LEVELS_H264_42;
            D3D12_VIDEO_ENCODER_PROFILE_HEVC hevc_profile = D3D12_VIDEO_ENCODER_PROFILE_HEVC_MAIN;
            D3D12_VIDEO_ENCODER_LEVEL_TIER_CONSTRAINTS_HEVC hevc_level{
                .Level = D3D12_VIDEO_ENCODER_LEVELS_HEVC_41,
                .Tier = D3D12_VIDEO_ENCODER_TIER_HEVC_MAIN
            };
            D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE rate_control_mode = D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR;
            D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAGS rate_control_flags = D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_NONE;
            D3D12_VIDEO_ENCODER_VALIDATION_FLAGS validation_flags = D3D12_VIDEO_ENCODER_VALIDATION_FLAG_NONE;
            D3D12_VIDEO_ENCODER_SUPPORT_FLAGS support_flags = D3D12_VIDEO_ENCODER_SUPPORT_FLAG_NONE;
            DXGI_COLOR_SPACE_TYPE nv12_color_space = DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709;
            uint32_t encoded_width = 0;
            uint32_t encoded_height = 0;
            uint32_t max_dpb_capacity = 0;
            uint32_t max_subregions = 1;
            uint32_t subregion_block_pixels_size = 16;
            uint32_t bitstream_alignment = 1;
            uint32_t metadata_alignment = 1;
            uint32_t max_metadata_size = 0;
            uint32_t use_rate_control_ext1 = 0;
            bool is_hevc = false;
        };

        HRESULT negotiate_capabilities(
            ID3D12VideoDevice3* video_device,
            const uint32_t width,
            const uint32_t height,
            const uint32_t fps_num,
            const uint32_t fps_den,
            const uint32_t gop_length,
            const uint64_t target_bitrate,
            const uint64_t peak_bitrate,
            const uint32_t qp,
            const uint32_t preferred_rc_mode,
            const bool is_hevc,
            negotiated_encoder_caps& caps,
            std::wstring& error_out)
        {
            caps.is_hevc = is_hevc;
            const D3D12_VIDEO_ENCODER_CODEC codec = is_hevc
                ? D3D12_VIDEO_ENCODER_CODEC_HEVC
                : D3D12_VIDEO_ENCODER_CODEC_H264;

            D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC codec_feat{};
            codec_feat.Codec = codec;
            HRESULT hr = video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_CODEC, &codec_feat, sizeof(codec_feat));
            if (FAILED(hr) || !codec_feat.IsSupported)
            {
                error_out = is_hevc
                    ? L"D3D12 H.265 (HEVC) video encoding is not supported"
                    : L"D3D12 H.264 video encoding is not supported";
                return FAILED(hr) ? hr : E_NOTIMPL;
            }

            uint32_t min_cu_align = 1u;
            if (is_hevc)
            {
                D3D12_VIDEO_ENCODER_PROFILE_HEVC candidate = D3D12_VIDEO_ENCODER_PROFILE_HEVC_MAIN;
                D3D12_FEATURE_DATA_VIDEO_ENCODER_INPUT_FORMAT fmt_feat{};
                fmt_feat.Codec = codec;
                fmt_feat.Profile.DataSize = sizeof(candidate);
                fmt_feat.Profile.pHEVCProfile = &candidate;
                fmt_feat.Format = DXGI_FORMAT_NV12;
                if (FAILED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_INPUT_FORMAT, &fmt_feat, sizeof(fmt_feat))) || !fmt_feat.IsSupported)
                {
                    error_out = L"D3D12 HEVC Main NV12 input format is not supported";
                    return E_NOTIMPL;
                }

                D3D12_VIDEO_ENCODER_CODEC_PICTURE_CONTROL_SUPPORT_HEVC pic_support{};
                D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC_PICTURE_CONTROL_SUPPORT pic_feat{};
                pic_feat.Codec = codec;
                pic_feat.Profile.DataSize = sizeof(candidate);
                pic_feat.Profile.pHEVCProfile = &candidate;
                pic_feat.PictureSupport.DataSize = sizeof(pic_support);
                pic_feat.PictureSupport.pHEVCSupport = &pic_support;
                if (FAILED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_CODEC_PICTURE_CONTROL_SUPPORT, &pic_feat, sizeof(pic_feat)))
                    || !pic_feat.IsSupported
                    || pic_support.MaxDPBCapacity < 2
                    || pic_support.MaxL0ReferencesForP < 1)
                {
                    error_out = L"D3D12 HEVC picture control limits are insufficient";
                    return E_NOTIMPL;
                }

                bool found_cfg = false;
                D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_HEVC cfg_support{};
                constexpr D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_CUSIZE max_cus[] = {
                    D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_CUSIZE_32x32,
                    D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_CUSIZE_64x64,
                    D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_CUSIZE_16x16
                };
                constexpr D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_CUSIZE min_cus[] = {
                    D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_CUSIZE_16x16,
                    D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_CUSIZE_8x8
                };
                constexpr D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_TUSIZE max_tus[] = {
                    D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_TUSIZE_32x32,
                    D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_TUSIZE_16x16,
                    D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_TUSIZE_8x8
                };
                constexpr D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_TUSIZE min_tus[] = {
                    D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_TUSIZE_4x4,
                    D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_TUSIZE_8x8
                };
                constexpr UCHAR depths[] = { 3, 2, 4, 1, 0 };

                for (const auto max_cu : max_cus)
                {
                    for (const auto min_cu : min_cus)
                    {
                        if (min_cu > max_cu)
                            continue;
                        for (const auto max_tu : max_tus)
                        {
                            if (static_cast<uint32_t>(max_tu) + 2u > static_cast<uint32_t>(max_cu) + 3u)
                                continue;
                            for (const auto min_tu : min_tus)
                            {
                                if (min_tu > max_tu)
                                    continue;
                                const uint32_t max_depth = (static_cast<uint32_t>(max_cu) + 3u) - (static_cast<uint32_t>(min_tu) + 2u);
                                for (const UCHAR d_inter : depths)
                                {
                                    if (d_inter > max_depth)
                                        continue;
                                    for (const UCHAR d_intra : depths)
                                    {
                                        if (d_intra > max_depth)
                                            continue;
                                        cfg_support = {};
                                        cfg_support.MinLumaCodingUnitSize = min_cu;
                                        cfg_support.MaxLumaCodingUnitSize = max_cu;
                                        cfg_support.MinLumaTransformUnitSize = min_tu;
                                        cfg_support.MaxLumaTransformUnitSize = max_tu;
                                        cfg_support.max_transform_hierarchy_depth_inter = d_inter;
                                        cfg_support.max_transform_hierarchy_depth_intra = d_intra;

                                        D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT cfg_feat{};
                                        cfg_feat.Codec = codec;
                                        cfg_feat.Profile.DataSize = sizeof(candidate);
                                        cfg_feat.Profile.pHEVCProfile = &candidate;
                                        cfg_feat.CodecSupportLimits.DataSize = sizeof(cfg_support);
                                        cfg_feat.CodecSupportLimits.pHEVCSupport = &cfg_support;
                                        if (SUCCEEDED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT, &cfg_feat, sizeof(cfg_feat)))
                                            && cfg_feat.IsSupported)
                                        {
                                            found_cfg = true;
                                            break;
                                        }
                                    }
                                    if (found_cfg)
                                        break;
                                }
                                if (found_cfg)
                                    break;
                            }
                            if (found_cfg)
                                break;
                        }
                        if (found_cfg)
                            break;
                    }
                    if (found_cfg)
                        break;
                }

                if (!found_cfg)
                {
                    error_out = L"No supported D3D12 HEVC Main coding unit configuration found";
                    return E_NOTIMPL;
                }

                caps.hevc_profile = candidate;
                caps.max_dpb_capacity = pic_support.MaxDPBCapacity;
                caps.hevc_config = {};
                caps.hevc_config.MinLumaCodingUnitSize = cfg_support.MinLumaCodingUnitSize;
                caps.hevc_config.MaxLumaCodingUnitSize = cfg_support.MaxLumaCodingUnitSize;
                caps.hevc_config.MinLumaTransformUnitSize = cfg_support.MinLumaTransformUnitSize;
                caps.hevc_config.MaxLumaTransformUnitSize = cfg_support.MaxLumaTransformUnitSize;
                caps.hevc_config.max_transform_hierarchy_depth_inter = cfg_support.max_transform_hierarchy_depth_inter;
                caps.hevc_config.max_transform_hierarchy_depth_intra = cfg_support.max_transform_hierarchy_depth_intra;
                if ((cfg_support.SupportFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_HEVC_FLAG_SAO_FILTER_SUPPORT) != 0)
                    caps.hevc_config.ConfigurationFlags |= D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_FLAG_ENABLE_SAO_FILTER;
                if ((cfg_support.SupportFlags & (D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_HEVC_FLAG_ASYMETRIC_MOTION_PARTITION_SUPPORT
                        | D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_HEVC_FLAG_ASYMETRIC_MOTION_PARTITION_REQUIRED)) != 0)
                {
                    caps.hevc_config.ConfigurationFlags |= D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_FLAG_USE_ASYMETRIC_MOTION_PARTITION;
                }
                if ((cfg_support.SupportFlags & (D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_HEVC_FLAG_INTRA_SMOOTHING_DISABLED_SUPPORT
                        | D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_HEVC_FLAG_INTRA_SMOOTHING_DISABLED_REQUIRED)) != 0)
                {
                    caps.hevc_config.ConfigurationFlags |= D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_FLAG_INTRA_SMOOTHING_DISABLED;
                }

                caps.hevc_gop = {
                    .GOPLength = std::clamp(gop_length > 0 ? gop_length : 120u, 1u, 120u),
                    .PPicturePeriod = 1,
                    .log2_max_pic_order_cnt_lsb_minus4 = 4
                };
                min_cu_align = 1u << (static_cast<uint32_t>(caps.hevc_config.MinLumaCodingUnitSize) + 3u);
            }
            else
            {
                constexpr D3D12_VIDEO_ENCODER_PROFILE_H264 preferred_profiles[] = {
                    D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH,
                    D3D12_VIDEO_ENCODER_PROFILE_H264_MAIN
                };

                bool found_profile = false;
                D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_H264 cfg_support{};
                D3D12_VIDEO_ENCODER_CODEC_PICTURE_CONTROL_SUPPORT_H264 pic_support{};

                for (auto candidate : preferred_profiles)
                {
                    D3D12_FEATURE_DATA_VIDEO_ENCODER_INPUT_FORMAT fmt_feat{};
                    fmt_feat.Codec = codec;
                    fmt_feat.Profile.DataSize = sizeof(candidate);
                    fmt_feat.Profile.pH264Profile = &candidate;
                    fmt_feat.Format = DXGI_FORMAT_NV12;
                    if (FAILED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_INPUT_FORMAT, &fmt_feat, sizeof(fmt_feat))) || !fmt_feat.IsSupported)
                        continue;

                    D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT cfg_feat{};
                    cfg_feat.Codec = codec;
                    cfg_feat.Profile.DataSize = sizeof(candidate);
                    cfg_feat.Profile.pH264Profile = &candidate;
                    cfg_feat.CodecSupportLimits.DataSize = sizeof(cfg_support);
                    cfg_feat.CodecSupportLimits.pH264Support = &cfg_support;
                    if (FAILED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT, &cfg_feat, sizeof(cfg_feat))) || !cfg_feat.IsSupported)
                        continue;

                    D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC_PICTURE_CONTROL_SUPPORT pic_feat{};
                    pic_feat.Codec = codec;
                    pic_feat.Profile.DataSize = sizeof(candidate);
                    pic_feat.Profile.pH264Profile = &candidate;
                    pic_feat.PictureSupport.DataSize = sizeof(pic_support);
                    pic_feat.PictureSupport.pH264Support = &pic_support;
                    if (FAILED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_CODEC_PICTURE_CONTROL_SUPPORT, &pic_feat, sizeof(pic_feat))) || !pic_feat.IsSupported)
                        continue;

                    if (pic_support.MaxDPBCapacity < 2 || pic_support.MaxL0ReferencesForP < 1)
                        continue;

                    caps.profile = candidate;
                    caps.max_dpb_capacity = pic_support.MaxDPBCapacity;
                    found_profile = true;
                    break;
                }

                if (!found_profile)
                {
                    error_out = L"No supported D3D12 H.264 High/Main NV12 profile found";
                    return E_NOTIMPL;
                }

                caps.codec_config = {};
                if ((cfg_support.SupportFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_H264_FLAG_CABAC_ENCODING_SUPPORT) != 0)
                    caps.codec_config.ConfigurationFlags |= D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_ENABLE_CABAC_ENCODING;
                if (caps.profile == D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH &&
                    (cfg_support.SupportFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_H264_FLAG_ADAPTIVE_8x8_TRANSFORM_ENCODING_SUPPORT) != 0)
                {
                    caps.codec_config.ConfigurationFlags |= D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_USE_ADAPTIVE_8x8_TRANSFORM;
                }
                caps.codec_config.DirectModeConfig = D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_DIRECT_MODES_DISABLED;
                if ((cfg_support.DisableDeblockingFilterSupportedModes &
                        D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_SLICES_DEBLOCKING_MODE_FLAG_0_ALL_LUMA_CHROMA_SLICE_BLOCK_EDGES_ALWAYS_FILTERED) == 0 &&
                    (cfg_support.DisableDeblockingFilterSupportedModes &
                        D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_SLICES_DEBLOCKING_MODE_FLAG_2_DISABLE_SLICE_BOUNDARIES_BLOCKS) != 0)
                {
                    caps.codec_config.DisableDeblockingFilterConfig =
                        D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_SLICES_DEBLOCKING_MODE_2_DISABLE_SLICE_BOUNDARIES_BLOCKS;
                }
                else if ((cfg_support.DisableDeblockingFilterSupportedModes &
                        D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_SLICES_DEBLOCKING_MODE_FLAG_0_ALL_LUMA_CHROMA_SLICE_BLOCK_EDGES_ALWAYS_FILTERED) == 0 &&
                    (cfg_support.DisableDeblockingFilterSupportedModes &
                        D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_SLICES_DEBLOCKING_MODE_FLAG_1_DISABLE_ALL_SLICE_BLOCK_EDGES) != 0)
                {
                    caps.codec_config.DisableDeblockingFilterConfig =
                        D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_SLICES_DEBLOCKING_MODE_1_DISABLE_ALL_SLICE_BLOCK_EDGES;
                }
                else
                {
                    caps.codec_config.DisableDeblockingFilterConfig =
                        D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_SLICES_DEBLOCKING_MODE_0_ALL_LUMA_CHROMA_SLICE_BLOCK_EDGES_ALWAYS_FILTERED;
                }

                caps.gop = {
                    .GOPLength = std::clamp(gop_length > 0 ? gop_length : 120u, 1u, 120u),
                    .PPicturePeriod = 1,
                    .pic_order_cnt_type = 0,
                    .log2_max_frame_num_minus4 = 4,
                    .log2_max_pic_order_cnt_lsb_minus4 = 4
                };
            }

            const uint64_t avg_bitrate = target_bitrate > 0 ? target_bitrate : 12000000ull;
            const uint64_t max_bitrate = peak_bitrate > avg_bitrate ? peak_bitrate : avg_bitrate * 3ull / 2ull;
            const uint32_t safe_qp = std::clamp(qp > 0 ? qp : 20u, 10u, 45u);

            caps.vbr = {};
            caps.vbr.TargetAvgBitRate = avg_bitrate;
            caps.vbr.PeakBitRate = max_bitrate;

            caps.cbr = {};
            caps.cbr.TargetBitRate = avg_bitrate;

            caps.cqp = {
                .ConstantQP_FullIntracodedFrame = safe_qp,
                .ConstantQP_InterPredictedFrame_PrevRefOnly = std::min(safe_qp + 2u, 51u),
                .ConstantQP_InterPredictedFrame_BiDirectionalRef = std::min(safe_qp + 4u, 51u)
            };

            std::array<D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE, 3> rc_candidates{
                D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR,
                D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR,
                D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CQP
            };
            if (preferred_rc_mode == fve_rc_mode_cbr)
            {
                rc_candidates = {
                    D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR,
                    D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR,
                    D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CQP
                };
            }
            else if (preferred_rc_mode == fve_rc_mode_cqp)
            {
                rc_candidates = {
                    D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CQP,
                    D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR,
                    D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR
                };
            }

            uint32_t enc_w = static_cast<uint32_t>(align_up(width, min_cu_align));
            uint32_t enc_h = static_cast<uint32_t>(align_up(height, min_cu_align));
            D3D12_FEATURE_DATA_VIDEO_ENCODER_OUTPUT_RESOLUTION_RATIOS_COUNT ratios_count{};
            ratios_count.Codec = codec;
            D3D12_FEATURE_DATA_VIDEO_ENCODER_OUTPUT_RESOLUTION out_res{};
            out_res.Codec = codec;
            std::vector<D3D12_VIDEO_ENCODER_PICTURE_RESOLUTION_RATIO_DESC> ratios;
            if (SUCCEEDED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_OUTPUT_RESOLUTION_RATIOS_COUNT, &ratios_count, sizeof(ratios_count)))
                && ratios_count.ResolutionRatiosCount > 0)
            {
                ratios.resize(ratios_count.ResolutionRatiosCount);
                out_res.ResolutionRatiosCount = ratios_count.ResolutionRatiosCount;
                out_res.pResolutionRatios = ratios.data();
            }
            if (SUCCEEDED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_OUTPUT_RESOLUTION, &out_res, sizeof(out_res)))
                && out_res.IsSupported)
            {
                const uint32_t mult_w = std::max(min_cu_align, out_res.ResolutionWidthMultipleRequirement);
                const uint32_t mult_h = std::max(min_cu_align, out_res.ResolutionHeightMultipleRequirement);
                const uint32_t aligned_w = static_cast<uint32_t>(align_up(width, mult_w));
                const uint32_t aligned_h = static_cast<uint32_t>(align_up(height, mult_h));
                const uint32_t max_align = std::max(16u, min_cu_align);
                if (aligned_w <= align_up(width, max_align) && aligned_h <= align_up(height, max_align))
                {
                    enc_w = aligned_w;
                    enc_h = aligned_h;
                }
            }
            caps.encoded_width = enc_w;
            caps.encoded_height = enc_h;

            const D3D12_VIDEO_ENCODER_PICTURE_RESOLUTION_DESC res_desc{ .Width = enc_w, .Height = enc_h };
            bool support_ok = false;

            for (const auto rc_mode : rc_candidates)
            {
                D3D12_FEATURE_DATA_VIDEO_ENCODER_RATE_CONTROL_MODE rc_feat{};
                rc_feat.Codec = codec;
                rc_feat.RateControlMode = rc_mode;
                if (FAILED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_RATE_CONTROL_MODE, &rc_feat, sizeof(rc_feat))) || !rc_feat.IsSupported)
                    continue;

                D3D12_VIDEO_ENCODER_PROFILE_H264 suggested_h264_profile = caps.profile;
                D3D12_VIDEO_ENCODER_LEVELS_H264 suggested_h264_level = D3D12_VIDEO_ENCODER_LEVELS_H264_42;
                D3D12_VIDEO_ENCODER_PROFILE_HEVC suggested_hevc_profile = caps.hevc_profile;
                D3D12_VIDEO_ENCODER_LEVEL_TIER_CONSTRAINTS_HEVC suggested_hevc_level = caps.hevc_level;
                D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOLUTION_SUPPORT_LIMITS res_limits{};

                D3D12_FEATURE_DATA_VIDEO_ENCODER_SUPPORT support{};
                support.Codec = codec;
                support.InputFormat = DXGI_FORMAT_NV12;
                if (is_hevc)
                {
                    support.CodecConfiguration.DataSize = sizeof(caps.hevc_config);
                    support.CodecConfiguration.pHEVCConfig = &caps.hevc_config;
                    support.CodecGopSequence.DataSize = sizeof(caps.hevc_gop);
                    support.CodecGopSequence.pHEVCGroupOfPictures = &caps.hevc_gop;
                    support.SuggestedProfile.DataSize = sizeof(suggested_hevc_profile);
                    support.SuggestedProfile.pHEVCProfile = &suggested_hevc_profile;
                    support.SuggestedLevel.DataSize = sizeof(suggested_hevc_level);
                    support.SuggestedLevel.pHEVCLevelSetting = &suggested_hevc_level;
                }
                else
                {
                    support.CodecConfiguration.DataSize = sizeof(caps.codec_config);
                    support.CodecConfiguration.pH264Config = &caps.codec_config;
                    support.CodecGopSequence.DataSize = sizeof(caps.gop);
                    support.CodecGopSequence.pH264GroupOfPictures = &caps.gop;
                    support.SuggestedProfile.DataSize = sizeof(suggested_h264_profile);
                    support.SuggestedProfile.pH264Profile = &suggested_h264_profile;
                    support.SuggestedLevel.DataSize = sizeof(suggested_h264_level);
                    support.SuggestedLevel.pH264LevelSetting = &suggested_h264_level;
                }
                support.RateControl.Mode = rc_mode;
                support.RateControl.Flags = D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_NONE;
                support.RateControl.TargetFrameRate = { .Numerator = fps_num, .Denominator = fps_den };
                if (rc_mode == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR)
                {
                    support.RateControl.ConfigParams.DataSize = sizeof(caps.vbr);
                    support.RateControl.ConfigParams.pConfiguration_VBR = &caps.vbr;
                }
                else if (rc_mode == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR)
                {
                    support.RateControl.ConfigParams.DataSize = sizeof(caps.cbr);
                    support.RateControl.ConfigParams.pConfiguration_CBR = &caps.cbr;
                }
                else
                {
                    support.RateControl.ConfigParams.DataSize = sizeof(caps.cqp);
                    support.RateControl.ConfigParams.pConfiguration_CQP = &caps.cqp;
                }

                support.IntraRefresh = D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE_NONE;
                support.SubregionFrameEncoding = D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE_FULL_FRAME;
                support.ResolutionsListCount = 1;
                support.pResolutionList = &res_desc;
                support.MaxReferenceFramesInDPB = dx12_h264_encoder::k_dpb_count;
                support.pResolutionDependentSupport = &res_limits;

                hr = video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_SUPPORT, &support, sizeof(support));
                caps.validation_flags = support.ValidationFlags;
                caps.support_flags = support.SupportFlags;

                if (SUCCEEDED(hr) &&
                    (support.SupportFlags & D3D12_VIDEO_ENCODER_SUPPORT_FLAG_GENERAL_SUPPORT_OK) != 0 &&
                    support.ValidationFlags == D3D12_VIDEO_ENCODER_VALIDATION_FLAG_NONE)
                {
                    caps.rate_control_mode = rc_mode;
                    caps.rate_control_flags = D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_NONE;
                    caps.use_rate_control_ext1 = 0;
                    if (is_hevc)
                    {
                        caps.hevc_profile = suggested_hevc_profile;
                        caps.hevc_level = suggested_hevc_level;
                    }
                    else
                    {
                        caps.profile = suggested_h264_profile;
                        caps.level = suggested_h264_level;
                    }
                    caps.max_subregions = std::max(1u, res_limits.MaxSubregionsNumber);
                    caps.subregion_block_pixels_size = std::max(1u, res_limits.SubregionBlockPixelsSize);

                    constexpr auto need_flags =
                        D3D12_VIDEO_ENCODER_SUPPORT_FLAG_RATE_CONTROL_EXTENSION1_SUPPORT |
                        D3D12_VIDEO_ENCODER_SUPPORT_FLAG_RATE_CONTROL_QUALITY_VS_SPEED_AVAILABLE;
                    if ((support.SupportFlags & need_flags) == need_flags)
                    {
                        caps.vbr1 = {};
                        caps.vbr1.TargetAvgBitRate = caps.vbr.TargetAvgBitRate;
                        caps.vbr1.PeakBitRate = caps.vbr.PeakBitRate;
                        caps.vbr1.QualityVsSpeed = 0;

                        caps.cbr1 = {};
                        caps.cbr1.TargetBitRate = caps.cbr.TargetBitRate;
                        caps.cbr1.QualityVsSpeed = 0;

                        caps.cqp1 = {
                            .ConstantQP_FullIntracodedFrame = caps.cqp.ConstantQP_FullIntracodedFrame,
                            .ConstantQP_InterPredictedFrame_PrevRefOnly = caps.cqp.ConstantQP_InterPredictedFrame_PrevRefOnly,
                            .ConstantQP_InterPredictedFrame_BiDirectionalRef = caps.cqp.ConstantQP_InterPredictedFrame_BiDirectionalRef,
                            .QualityVsSpeed = 0
                        };

                        D3D12_VIDEO_ENCODER_PROFILE_H264 s1_h264_profile = caps.profile;
                        D3D12_VIDEO_ENCODER_LEVELS_H264 s1_h264_level = caps.level;
                        D3D12_VIDEO_ENCODER_PROFILE_HEVC s1_hevc_profile = caps.hevc_profile;
                        D3D12_VIDEO_ENCODER_LEVEL_TIER_CONSTRAINTS_HEVC s1_hevc_level = caps.hevc_level;
                        D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOLUTION_SUPPORT_LIMITS s1_limits{};
                        D3D12_FEATURE_DATA_VIDEO_ENCODER_SUPPORT1 support1{};
                        support1.Codec = codec;
                        support1.InputFormat = DXGI_FORMAT_NV12;
                        support1.CodecConfiguration = support.CodecConfiguration;
                        support1.CodecGopSequence = support.CodecGopSequence;
                        support1.RateControl.Mode = rc_mode;
                        support1.RateControl.Flags =
                            D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_ENABLE_EXTENSION1_SUPPORT |
                            D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_ENABLE_QUALITY_VS_SPEED;
                        support1.RateControl.TargetFrameRate = { .Numerator = fps_num, .Denominator = fps_den };
                        if (rc_mode == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR)
                        {
                            support1.RateControl.ConfigParams.DataSize = sizeof(caps.vbr1);
                            support1.RateControl.ConfigParams.pConfiguration_VBR1 = &caps.vbr1;
                        }
                        else if (rc_mode == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR)
                        {
                            support1.RateControl.ConfigParams.DataSize = sizeof(caps.cbr1);
                            support1.RateControl.ConfigParams.pConfiguration_CBR1 = &caps.cbr1;
                        }
                        else
                        {
                            support1.RateControl.ConfigParams.DataSize = sizeof(caps.cqp1);
                            support1.RateControl.ConfigParams.pConfiguration_CQP1 = &caps.cqp1;
                        }
                        support1.IntraRefresh = D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE_NONE;
                        support1.SubregionFrameEncoding = D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE_FULL_FRAME;
                        support1.ResolutionsListCount = 1;
                        support1.pResolutionList = &res_desc;
                        support1.MaxReferenceFramesInDPB = dx12_h264_encoder::k_dpb_count;
                        if (is_hevc)
                        {
                            support1.SuggestedProfile.DataSize = sizeof(s1_hevc_profile);
                            support1.SuggestedProfile.pHEVCProfile = &s1_hevc_profile;
                            support1.SuggestedLevel.DataSize = sizeof(s1_hevc_level);
                            support1.SuggestedLevel.pHEVCLevelSetting = &s1_hevc_level;
                        }
                        else
                        {
                            support1.SuggestedProfile.DataSize = sizeof(s1_h264_profile);
                            support1.SuggestedProfile.pH264Profile = &s1_h264_profile;
                            support1.SuggestedLevel.DataSize = sizeof(s1_h264_level);
                            support1.SuggestedLevel.pH264LevelSetting = &s1_h264_level;
                        }
                        support1.pResolutionDependentSupport = &s1_limits;

                        if (SUCCEEDED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_SUPPORT1, &support1, sizeof(support1))) &&
                            (support1.SupportFlags & D3D12_VIDEO_ENCODER_SUPPORT_FLAG_GENERAL_SUPPORT_OK) != 0 &&
                            support1.ValidationFlags == D3D12_VIDEO_ENCODER_VALIDATION_FLAG_NONE)
                        {
                            caps.rate_control_flags = support1.RateControl.Flags;
                            caps.support_flags = support1.SupportFlags;
                            caps.use_rate_control_ext1 = 1;
                            if (is_hevc)
                            {
                                caps.hevc_profile = s1_hevc_profile;
                                caps.hevc_level = s1_hevc_level;
                            }
                            else
                            {
                                caps.profile = s1_h264_profile;
                                caps.level = s1_h264_level;
                            }
                            caps.max_subregions = std::max(1u, s1_limits.MaxSubregionsNumber);
                            caps.subregion_block_pixels_size = std::max(1u, s1_limits.SubregionBlockPixelsSize);
                        }
                    }

                    if (!is_hevc && caps.profile == D3D12_VIDEO_ENCODER_PROFILE_H264_MAIN)
                    {
                        caps.codec_config.ConfigurationFlags &=
                            ~D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_USE_ADAPTIVE_8x8_TRANSFORM;
                    }

                    support_ok = true;
                    break;
                }
            }

            if (!support_ok)
            {
                error_out = std::format(
                    L"D3D12 {} encoder config rejected (validation=0x{:08X} support=0x{:08X})",
                    is_hevc ? L"HEVC" : L"H.264",
                    static_cast<unsigned int>(caps.validation_flags),
                    static_cast<unsigned int>(caps.support_flags));
                return E_NOTIMPL;
            }

            D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOURCE_REQUIREMENTS req{};
            req.Codec = codec;
            if (is_hevc)
            {
                req.Profile.DataSize = sizeof(caps.hevc_profile);
                req.Profile.pHEVCProfile = &caps.hevc_profile;
            }
            else
            {
                req.Profile.DataSize = sizeof(caps.profile);
                req.Profile.pH264Profile = &caps.profile;
            }
            req.InputFormat = DXGI_FORMAT_NV12;
            req.PictureTargetResolution = res_desc;
            hr = video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_RESOURCE_REQUIREMENTS, &req, sizeof(req));
            if (FAILED(hr) || !req.IsSupported)
            {
                const HRESULT fail_hr = FAILED(hr) ? hr : E_NOTIMPL;
                error_out = format_hr(L"CheckFeatureSupport(RESOURCE_REQUIREMENTS)", fail_hr);
                return fail_hr;
            }

            caps.bitstream_alignment = std::max(1u, req.CompressedBitstreamBufferAccessAlignment);
            caps.metadata_alignment = std::max(1u, req.EncoderMetadataBufferAccessAlignment);
            caps.max_metadata_size = std::max(4096u, req.MaxEncoderOutputMetadataBufferSize);

            constexpr DXGI_COLOR_SPACE_TYPE cs_candidates[] = {
                DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709
            };

            bool vp_supported = false;
            for (const auto out_cs : cs_candidates)
            {
                D3D12_FEATURE_DATA_VIDEO_PROCESS_SUPPORT vp_feat{};
                vp_feat.InputSample.Width = width;
                vp_feat.InputSample.Height = height;
                vp_feat.InputSample.Format.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                vp_feat.InputSample.Format.ColorSpace = DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
                vp_feat.InputFieldType = D3D12_VIDEO_FIELD_TYPE_NONE;
                vp_feat.InputStereoFormat = D3D12_VIDEO_FRAME_STEREO_FORMAT_NONE;
                vp_feat.InputFrameRate = { .Numerator = fps_num, .Denominator = fps_den };
                vp_feat.OutputFormat.Format = DXGI_FORMAT_NV12;
                vp_feat.OutputFormat.ColorSpace = out_cs;
                vp_feat.OutputStereoFormat = D3D12_VIDEO_FRAME_STEREO_FORMAT_NONE;
                vp_feat.OutputFrameRate = { .Numerator = fps_num, .Denominator = fps_den };

                if (SUCCEEDED(video_device->CheckFeatureSupport(D3D12_FEATURE_VIDEO_PROCESS_SUPPORT, &vp_feat, sizeof(vp_feat))) &&
                    (vp_feat.SupportFlags & D3D12_VIDEO_PROCESS_SUPPORT_FLAG_SUPPORTED) != 0)
                {
                    caps.nv12_color_space = out_cs;
                    vp_supported = true;
                    break;
                }
            }

            if (!vp_supported)
            {
                error_out = L"D3D12 VideoProcessor BGRA8->NV12 BT.709 conversion is not supported";
                return E_NOTIMPL;
            }

            return S_OK;
        }
        HRESULT probe_dx12_codec_support(
            ID3D11Device* dx11_device,
            const uint32_t width,
            const uint32_t height,
            const uint32_t fps_num,
            const uint32_t fps_den,
            const bool is_hevc,
            fve_probe_result& result,
            std::wstring& error_out)
        {
            result = {};
            if (width == 0 || height == 0 || (width & 1u) != 0 || (height & 1u) != 0)
            {
                error_out = L"Width and height must be positive even numbers";
                result.hresult = E_INVALIDARG;
                return E_INVALIDARG;
            }

            Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
            Microsoft::WRL::ComPtr<ID3D12Device> device;
            Microsoft::WRL::ComPtr<ID3D12VideoDevice3> video_device;
            LUID luid{};
            std::wstring adapter_name;
            const D3D12_VIDEO_ENCODER_CODEC codec = is_hevc
                ? D3D12_VIDEO_ENCODER_CODEC_HEVC
                : D3D12_VIDEO_ENCODER_CODEC_H264;
            HRESULT hr = resolve_adapter_and_create_dx12(dx11_device, codec, adapter, device, video_device, luid, adapter_name, error_out);
            if (FAILED(hr))
            {
                result.hresult = hr;
                return hr;
            }

            const size_t copy_len = std::min(adapter_name.size(), std::size(result.adapter_name) - 1);
            if (copy_len > 0)
                std::wmemcpy(result.adapter_name, adapter_name.data(), copy_len);
            result.adapter_name[copy_len] = L'\0';

            const uint32_t safe_fps_num = fps_num > 0 ? fps_num : 60u;
            const uint32_t safe_fps_den = fps_den > 0 ? fps_den : 1u;
            const uint32_t gop_length = std::clamp(safe_fps_num / safe_fps_den * 2u, 30u, 120u);
            const uint64_t pixels_per_sec = static_cast<uint64_t>(width) * static_cast<uint64_t>(height) * safe_fps_num / safe_fps_den;
            const uint64_t target_bitrate = std::clamp(pixels_per_sec / 10ull, 500000ull, 50000000ull);
            const uint64_t peak_bitrate = target_bitrate + target_bitrate / 2ull;

            negotiated_encoder_caps caps{};
            hr = negotiate_capabilities(video_device.Get(), width, height, safe_fps_num, safe_fps_den, gop_length, target_bitrate, peak_bitrate, 20u, fve_rc_mode_vbr, is_hevc, caps, error_out);
            result.hresult = hr;
            result.validation_flags = static_cast<uint32_t>(caps.validation_flags);
            result.support_flags = static_cast<uint32_t>(caps.support_flags);
            result.max_dpb_capacity = caps.max_dpb_capacity;
            result.supported = SUCCEEDED(hr) ? 1 : 0;
            return hr;
        }
    }

    HRESULT probe_dx12_h264_support(
        ID3D11Device* dx11_device,
        const uint32_t width,
        const uint32_t height,
        const uint32_t fps_num,
        const uint32_t fps_den,
        fve_probe_result& result,
        std::wstring& error_out)
    {
        return probe_dx12_codec_support(dx11_device, width, height, fps_num, fps_den, false, result, error_out);
    }

    HRESULT probe_dx12_hevc_support(
        ID3D11Device* dx11_device,
        const uint32_t width,
        const uint32_t height,
        const uint32_t fps_num,
        const uint32_t fps_den,
        fve_probe_result& result,
        std::wstring& error_out)
    {
        return probe_dx12_codec_support(dx11_device, width, height, fps_num, fps_den, true, result, error_out);
    }

    dx12_h264_encoder::~dx12_h264_encoder()
    {
        cleanup();
    }

    HRESULT dx12_h264_encoder::initialize(const fve_encoder_config& config, std::wstring& error_out)
    {
        if (!config.output_path || config.output_path[0] == L'\0')
        {
            error_out = L"Output path is required";
            return E_INVALIDARG;
        }

        std::vector<uint8_t> sps_pps;
        uint32_t profile_idc = 100;
        uint32_t level_idc = 42;
        if (const HRESULT hr = initialize_core(config, sps_pps, profile_idc, level_idc, error_out); FAILED(hr))
            return hr;

        const mf_muxer_config mux_config{
            .output_path = config.output_path,
            .sps_pps_annex_b = std::move(sps_pps),
            .video_bitrate = rate_control_mode_ == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR ? cbr_config_.TargetBitRate : vbr_config_.TargetAvgBitRate,
            .width = width_,
            .height = height_,
            .fps_num = fps_num_,
            .fps_den = fps_den_,
            .profile_idc = profile_idc,
            .level_idc = level_idc,
            .audio_sample_rate = config.audio_sample_rate,
            .audio_channels = config.audio_channels,
            .audio_bitrate = config.audio_bitrate,
            .audio_passthrough = (config.flags & fve_flag_audio_aac_passthrough) != 0 ? 1u : 0u,
            .is_hevc = is_hevc_ ? 1u : 0u
        };

        return muxer_.initialize(mux_config, error_out);
    }

    HRESULT dx12_h264_encoder::initialize_packet_mode(
        const fve_encoder_config& config,
        const fve_packet_callback callback,
        void* user_data,
        std::vector<uint8_t>& out_sps_pps,
        uint32_t& out_profile_idc,
        uint32_t& out_level_idc,
        std::wstring& error_out)
    {
        if (!callback)
        {
            error_out = L"Packet callback is required";
            return E_INVALIDARG;
        }

        packet_callback_ = callback;
        packet_user_data_ = user_data;
        return initialize_core(config, out_sps_pps, out_profile_idc, out_level_idc, error_out);
    }

    HRESULT dx12_h264_encoder::initialize_core(
        const fve_encoder_config& config,
        std::vector<uint8_t>& out_sps_pps,
        uint32_t& out_profile_idc,
        uint32_t& out_level_idc,
        std::wstring& error_out)
    {
        if (config.width == 0 || config.height == 0 || (config.width & 1u) != 0 || (config.height & 1u) != 0)
        {
            error_out = L"Width and height must be positive even numbers";
            return E_INVALIDARG;
        }

        is_hevc_ = (config.flags & fve_flag_codec_hevc) != 0;
        width_ = config.width;
        height_ = config.height;
        fps_num_ = config.fps_num > 0 ? config.fps_num : 60u;
        fps_den_ = config.fps_den > 0 ? config.fps_den : 1u;
        gop_length_ = std::clamp(config.gop_length > 0 ? config.gop_length : fps_num_ / fps_den_ * 2u, 1u, 120u);

        Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
        std::wstring adapter_name;
        auto* init_dx11 = static_cast<ID3D11Device*>(config.dx11_device);
        const D3D12_VIDEO_ENCODER_CODEC codec = is_hevc_
            ? D3D12_VIDEO_ENCODER_CODEC_HEVC
            : D3D12_VIDEO_ENCODER_CODEC_H264;
        HRESULT hr = resolve_adapter_and_create_dx12(init_dx11, codec, adapter, device_, video_device_, adapter_luid_, adapter_name, error_out);
        if (FAILED(hr))
            return hr;

        negotiated_encoder_caps caps{};
        hr = negotiate_capabilities(
            video_device_.Get(),
            width_,
            height_,
            fps_num_,
            fps_den_,
            gop_length_,
            config.target_bitrate,
            config.peak_bitrate,
            config.qp,
            config.flags & fve_rc_mode_mask,
            is_hevc_,
            caps,
            error_out);
        if (FAILED(hr))
            return hr;

        h264_profile_ = caps.profile;
        h264_level_ = caps.level;
        hevc_profile_ = caps.hevc_profile;
        hevc_level_ = caps.hevc_level;
        encoded_width_ = caps.encoded_width > 0 ? caps.encoded_width : width_;
        encoded_height_ = caps.encoded_height > 0 ? caps.encoded_height : height_;
        h264_config_ = caps.codec_config;
        h264_gop_ = caps.gop;
        hevc_config_ = caps.hevc_config;
        hevc_gop_ = caps.hevc_gop;
        rate_control_mode_ = caps.rate_control_mode;
        rate_control_flags_ = caps.rate_control_flags;
        use_rate_control_ext1_ = caps.use_rate_control_ext1 != 0;
        vbr_config_ = caps.vbr;
        cbr_config_ = caps.cbr;
        cqp_config_ = caps.cqp;
        vbr1_config_ = caps.vbr1;
        cbr1_config_ = caps.cbr1;
        cqp1_config_ = caps.cqp1;
        nv12_color_space_ = caps.nv12_color_space;
        max_subregions_ = caps.max_subregions;
        subregion_block_pixels_size_ = caps.subregion_block_pixels_size;
        require_texture_arrays_ = (caps.support_flags & D3D12_VIDEO_ENCODER_SUPPORT_FLAG_RECONSTRUCTED_FRAMES_REQUIRE_TEXTURE_ARRAYS) != 0;

        constexpr D3D12_COMMAND_QUEUE_DESC vp_queue_desc{
            .Type = D3D12_COMMAND_LIST_TYPE_VIDEO_PROCESS,
            .Priority = D3D12_COMMAND_QUEUE_PRIORITY_NORMAL,
            .Flags = D3D12_COMMAND_QUEUE_FLAG_NONE,
            .NodeMask = 0
        };
        hr = device_->CreateCommandQueue(&vp_queue_desc, IID_PPV_ARGS(&vp_queue_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateCommandQueue(VIDEO_PROCESS)", hr);
            return hr;
        }

        constexpr D3D12_COMMAND_QUEUE_DESC enc_queue_desc{
            .Type = D3D12_COMMAND_LIST_TYPE_VIDEO_ENCODE,
            .Priority = D3D12_COMMAND_QUEUE_PRIORITY_NORMAL,
            .Flags = D3D12_COMMAND_QUEUE_FLAG_NONE,
            .NodeMask = 0
        };
        hr = device_->CreateCommandQueue(&enc_queue_desc, IID_PPV_ARGS(&enc_queue_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateCommandQueue(VIDEO_ENCODE)", hr);
            return hr;
        }

        constexpr D3D12_COMMAND_QUEUE_DESC copy_queue_desc{
            .Type = D3D12_COMMAND_LIST_TYPE_COPY,
            .Priority = D3D12_COMMAND_QUEUE_PRIORITY_NORMAL,
            .Flags = D3D12_COMMAND_QUEUE_FLAG_NONE,
            .NodeMask = 0
        };
        hr = device_->CreateCommandQueue(&copy_queue_desc, IID_PPV_ARGS(&copy_queue_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateCommandQueue(COPY)", hr);
            return hr;
        }

        hr = device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&vp_fence_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateFence(vp)", hr);
            return hr;
        }
        hr = device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&enc_fence_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateFence(enc)", hr);
            return hr;
        }
        hr = device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&copy_fence_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateFence(copy)", hr);
            return hr;
        }

        vp_event_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        enc_event_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        copy_event_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        shared_event_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!vp_event_ || !enc_event_ || !copy_event_ || !shared_event_)
        {
            error_out = L"CreateEventW failed";
            return HRESULT_FROM_WIN32(GetLastError());
        }

        D3D12_VIDEO_PROCESS_INPUT_STREAM_DESC vp_in{};
        vp_in.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        vp_in.ColorSpace = DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
        vp_in.SourceAspectRatio = { .Numerator = 1, .Denominator = 1 };
        vp_in.DestinationAspectRatio = { .Numerator = 1, .Denominator = 1 };
        vp_in.FrameRate = { .Numerator = fps_num_, .Denominator = fps_den_ };
        vp_in.SourceSizeRange = { .MaxWidth = width_, .MaxHeight = height_, .MinWidth = width_, .MinHeight = height_ };
        vp_in.DestinationSizeRange = { .MaxWidth = width_, .MaxHeight = height_, .MinWidth = width_, .MinHeight = height_ };
        vp_in.FieldType = D3D12_VIDEO_FIELD_TYPE_NONE;
        vp_in.StereoFormat = D3D12_VIDEO_FRAME_STEREO_FORMAT_NONE;

        D3D12_VIDEO_PROCESS_OUTPUT_STREAM_DESC vp_out{};
        vp_out.Format = DXGI_FORMAT_NV12;
        vp_out.ColorSpace = nv12_color_space_;
        vp_out.AlphaFillMode = D3D12_VIDEO_PROCESS_ALPHA_FILL_MODE_OPAQUE;
        vp_out.FrameRate = { .Numerator = fps_num_, .Denominator = fps_den_ };
        vp_out.EnableStereo = FALSE;

        hr = video_device_->CreateVideoProcessor(0, &vp_out, 1, &vp_in, IID_PPV_ARGS(&video_processor_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateVideoProcessor", hr);
            return hr;
        }

        D3D12_VIDEO_ENCODER_DESC enc_desc{};
        enc_desc.NodeMask = 0;
        enc_desc.Flags = D3D12_VIDEO_ENCODER_FLAG_NONE;
        enc_desc.EncodeCodec = codec;
        if (is_hevc_)
        {
            enc_desc.EncodeProfile.DataSize = sizeof(hevc_profile_);
            enc_desc.EncodeProfile.pHEVCProfile = &hevc_profile_;
            enc_desc.CodecConfiguration.DataSize = sizeof(hevc_config_);
            enc_desc.CodecConfiguration.pHEVCConfig = &hevc_config_;
        }
        else
        {
            enc_desc.EncodeProfile.DataSize = sizeof(h264_profile_);
            enc_desc.EncodeProfile.pH264Profile = &h264_profile_;
            enc_desc.CodecConfiguration.DataSize = sizeof(h264_config_);
            enc_desc.CodecConfiguration.pH264Config = &h264_config_;
        }
        enc_desc.InputFormat = DXGI_FORMAT_NV12;
        enc_desc.MaxMotionEstimationPrecision = D3D12_VIDEO_ENCODER_MOTION_ESTIMATION_PRECISION_MODE_MAXIMUM;

        hr = video_device_->CreateVideoEncoder(&enc_desc, IID_PPV_ARGS(&video_encoder_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateVideoEncoder", hr);
            return hr;
        }

        const D3D12_VIDEO_ENCODER_PICTURE_RESOLUTION_DESC res_desc{ .Width = encoded_width_, .Height = encoded_height_ };
        D3D12_VIDEO_ENCODER_HEAP_DESC heap_desc{};
        heap_desc.NodeMask = 0;
        heap_desc.Flags = D3D12_VIDEO_ENCODER_HEAP_FLAG_NONE;
        heap_desc.EncodeCodec = codec;
        if (is_hevc_)
        {
            heap_desc.EncodeProfile.DataSize = sizeof(hevc_profile_);
            heap_desc.EncodeProfile.pHEVCProfile = &hevc_profile_;
            heap_desc.EncodeLevel.DataSize = sizeof(hevc_level_);
            heap_desc.EncodeLevel.pHEVCLevelSetting = &hevc_level_;
        }
        else
        {
            heap_desc.EncodeProfile.DataSize = sizeof(h264_profile_);
            heap_desc.EncodeProfile.pH264Profile = &h264_profile_;
            heap_desc.EncodeLevel.DataSize = sizeof(h264_level_);
            heap_desc.EncodeLevel.pH264LevelSetting = &h264_level_;
        }
        heap_desc.ResolutionsListCount = 1;
        heap_desc.pResolutionList = &res_desc;

        hr = video_device_->CreateVideoEncoderHeap(&heap_desc, IID_PPV_ARGS(&video_encoder_heap_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateVideoEncoderHeap", hr);
            return hr;
        }

        const auto default_heap = make_heap_props(D3D12_HEAP_TYPE_DEFAULT);
        const auto readback_heap = make_heap_props(D3D12_HEAP_TYPE_READBACK);

        constexpr auto dpb_flags = D3D12_RESOURCE_FLAG_VIDEO_ENCODE_REFERENCE_ONLY | D3D12_RESOURCE_FLAG_DENY_SHADER_RESOURCE;
        if (require_texture_arrays_)
        {
            const auto dpb_desc = make_texture_desc(DXGI_FORMAT_NV12, encoded_width_, encoded_height_, k_dpb_count, dpb_flags);
            hr = device_->CreateCommittedResource(&default_heap, D3D12_HEAP_FLAG_NONE, &dpb_desc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&dpb_array_));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateCommittedResource(dpbArray)", hr);
                return hr;
            }
        }
        else
        {
            const auto dpb_desc = make_texture_desc(DXGI_FORMAT_NV12, encoded_width_, encoded_height_, 1, dpb_flags);
            for (uint32_t i = 0; i < k_dpb_count; ++i)
            {
                hr = device_->CreateCommittedResource(&default_heap, D3D12_HEAP_FLAG_NONE, &dpb_desc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&dpb_textures_[i]));
                if (FAILED(hr))
                {
                    error_out = format_hr(L"CreateCommittedResource(dpbTexture)", hr);
                    return hr;
                }
            }
        }

        const uint64_t min_bitstream = std::max(4ull * 1024ull * 1024ull, static_cast<uint64_t>(encoded_width_) * encoded_height_ * 2ull);
        bitstream_buffer_size_ = align_up(min_bitstream, std::max<uint64_t>(caps.bitstream_alignment, 65536ull));
        raw_metadata_buffer_size_ = align_up(caps.max_metadata_size, std::max<uint64_t>(caps.metadata_alignment, 4096ull));
        const uint64_t resolved_need = sizeof(D3D12_VIDEO_ENCODER_OUTPUT_METADATA) +
            static_cast<uint64_t>(max_subregions_) * sizeof(D3D12_VIDEO_ENCODER_FRAME_SUBREGION_METADATA);
        resolved_metadata_buffer_size_ = align_up(resolved_need, 4096ull);

        const auto nv12_desc = make_texture_desc(DXGI_FORMAT_NV12, encoded_width_, encoded_height_, 1, D3D12_RESOURCE_FLAG_NONE);
        const auto bs_desc = make_buffer_desc(bitstream_buffer_size_);
        const auto raw_meta_desc = make_buffer_desc(raw_metadata_buffer_size_);
        const auto resolved_meta_desc = make_buffer_desc(resolved_metadata_buffer_size_);

        for (uint32_t i = 0; i < k_slot_count; ++i)
        {
            auto& slot = slots_[i];
            hr = device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_VIDEO_PROCESS, IID_PPV_ARGS(&slot.vp_allocator));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateCommandAllocator(vp)", hr);
                return hr;
            }
            hr = device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_VIDEO_ENCODE, IID_PPV_ARGS(&slot.enc_allocator));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateCommandAllocator(enc)", hr);
                return hr;
            }
            hr = device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COPY, IID_PPV_ARGS(&slot.copy_allocator));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateCommandAllocator(copy)", hr);
                return hr;
            }

            hr = device_->CreateCommittedResource(&default_heap, D3D12_HEAP_FLAG_NONE, &nv12_desc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&slot.nv12_input));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateCommittedResource(nv12Input)", hr);
                return hr;
            }
            hr = device_->CreateCommittedResource(&default_heap, D3D12_HEAP_FLAG_NONE, &bs_desc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&slot.compressed_bitstream));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateCommittedResource(bitstream)", hr);
                return hr;
            }
            hr = device_->CreateCommittedResource(&default_heap, D3D12_HEAP_FLAG_NONE, &raw_meta_desc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&slot.raw_metadata));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateCommittedResource(rawMetadata)", hr);
                return hr;
            }
            hr = device_->CreateCommittedResource(&readback_heap, D3D12_HEAP_FLAG_NONE, &resolved_meta_desc, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&slot.resolved_metadata));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateCommittedResource(resolvedMetadata)", hr);
                return hr;
            }
            hr = device_->CreateCommittedResource(&readback_heap, D3D12_HEAP_FLAG_NONE, &bs_desc, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&slot.bitstream_readback));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateCommittedResource(bitstreamReadback)", hr);
                return hr;
            }
        }

        hr = device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_VIDEO_PROCESS, slots_[0].vp_allocator.Get(), nullptr, IID_PPV_ARGS(&vp_cmd_list_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateCommandList(vp)", hr);
            return hr;
        }
        if (FAILED(hr = vp_cmd_list_->Close()))
        {
            error_out = format_hr(L"vpCmdList::Close(init)", hr);
            return hr;
        }

        hr = device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_VIDEO_ENCODE, slots_[0].enc_allocator.Get(), nullptr, IID_PPV_ARGS(&enc_cmd_list_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateCommandList(enc)", hr);
            return hr;
        }
        if (FAILED(hr = enc_cmd_list_->Close()))
        {
            error_out = format_hr(L"encCmdList::Close(init)", hr);
            return hr;
        }

        hr = device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COPY, slots_[0].copy_allocator.Get(), nullptr, IID_PPV_ARGS(&copy_cmd_list_));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateCommandList(copy)", hr);
            return hr;
        }
        if (FAILED(hr = copy_cmd_list_->Close()))
        {
            error_out = format_hr(L"copyCmdList::Close(init)", hr);
            return hr;
        }

        if (init_dx11)
        {
            if (FAILED(hr = ensure_dx11_interop(init_dx11, error_out)))
                return hr;
        }

        if (is_hevc_)
        {
            const uint32_t min_cb_size = 1u << (static_cast<uint32_t>(hevc_config_.MinLumaCodingUnitSize) + 3u);
            const uint32_t block_align = std::max(min_cb_size, subregion_block_pixels_size_);
            const uint32_t coded_w = static_cast<uint32_t>(align_up(encoded_width_, block_align));
            const uint32_t coded_h = static_cast<uint32_t>(align_up(encoded_height_, block_align));
            const hevc_header_params header_params{
                .width = width_,
                .height = height_,
                .encoded_width = coded_w,
                .encoded_height = coded_h,
                .fps_num = fps_num_,
                .fps_den = fps_den_,
                .profile_idc = hevc_profile_enum_to_idc(hevc_profile_),
                .tier_flag = hevc_level_.Tier == D3D12_VIDEO_ENCODER_TIER_HEVC_HIGH ? 1u : 0u,
                .level_idc = hevc_level_enum_to_idc(hevc_level_.Level),
                .min_cu_size_enum = static_cast<uint32_t>(hevc_config_.MinLumaCodingUnitSize),
                .max_cu_size_enum = static_cast<uint32_t>(hevc_config_.MaxLumaCodingUnitSize),
                .min_tu_size_enum = static_cast<uint32_t>(hevc_config_.MinLumaTransformUnitSize),
                .max_tu_size_enum = static_cast<uint32_t>(hevc_config_.MaxLumaTransformUnitSize),
                .max_transform_hierarchy_depth_inter = hevc_config_.max_transform_hierarchy_depth_inter,
                .max_transform_hierarchy_depth_intra = hevc_config_.max_transform_hierarchy_depth_intra,
                .log2_max_pic_order_cnt_lsb_minus4 = hevc_gop_.log2_max_pic_order_cnt_lsb_minus4,
                .amp_enabled = (hevc_config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_FLAG_USE_ASYMETRIC_MOTION_PARTITION) != 0,
                .sao_enabled = (hevc_config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_FLAG_ENABLE_SAO_FILTER) != 0,
                .transform_skip_enabled = (hevc_config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_FLAG_ENABLE_TRANSFORM_SKIPPING) != 0,
                .constrained_intra_pred = (hevc_config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_FLAG_USE_CONSTRAINED_INTRAPREDICTION) != 0,
                .strong_intra_smoothing_enabled = false,
                .loop_filter_across_slices_disabled = (hevc_config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_HEVC_FLAG_DISABLE_LOOP_FILTER_ACROSS_SLICES) != 0,
                .cu_qp_delta_enabled = true,
                .reserved = 0
            };

            out_profile_idc = header_params.profile_idc;
            out_level_idc = header_params.level_idc;
            out_sps_pps = build_hevc_vps_sps_pps_annex_b(header_params);
            return S_OK;
        }

        const h264_header_params header_params{
            .width = width_,
            .height = height_,
            .fps_num = fps_num_,
            .fps_den = fps_den_,
            .profile_idc = profile_enum_to_idc(h264_profile_),
            .level_idc = level_enum_to_idc(h264_level_),
            .log2_max_frame_num_minus4 = h264_gop_.log2_max_frame_num_minus4,
            .log2_max_pic_order_cnt_lsb_minus4 = h264_gop_.log2_max_pic_order_cnt_lsb_minus4,
            .max_num_ref_frames = 1,
            .cabac = (h264_config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_ENABLE_CABAC_ENCODING) != 0,
            .enable_transform_block = (h264_config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_USE_ADAPTIVE_8x8_TRANSFORM) != 0,
            .constrained_intra_pred = (h264_config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_USE_CONSTRAINED_INTRAPREDICTION) != 0,
            .reserved = 0
        };

        out_profile_idc = header_params.profile_idc;
        out_level_idc = header_params.level_idc;
        out_sps_pps = build_h264_sps_pps_annex_b(header_params);
        return S_OK;
    }

    HRESULT dx12_h264_encoder::begin_chunk(const uint64_t start_frame_index, const uint32_t idr_pic_id, std::wstring& error_out)
    {
        if (finalized_)
            return E_UNEXPECTED;

        if (const HRESULT hr = flush_chunk(error_out); FAILED(hr))
            return hr;

        current_frame_index_ = start_frame_index;
        frame_in_gop_ = 0;
        idr_pic_id_base_ = idr_pic_id & 0xFFFFu;
        chunk_start_frame_index_ = start_frame_index;
        force_next_idr_ = true;
        last_valid_nv12_slot_ = -1;
        return S_OK;
    }

    HRESULT dx12_h264_encoder::flush_chunk(std::wstring& error_out)
    {
        HRESULT first_hr = S_OK;
        while (!encode_order_.empty())
        {
            if (const HRESULT hr = flush_next_encode(error_out); FAILED(hr) && SUCCEEDED(first_hr))
                first_hr = hr;
        }
        while (!copy_order_.empty())
        {
            if (const HRESULT hr = flush_next_copy(error_out); FAILED(hr) && SUCCEEDED(first_hr))
                first_hr = hr;
        }
        return first_hr;
    }

    HRESULT dx12_h264_encoder::ensure_dx11_interop(ID3D11Device* device, std::wstring& error_out)
    {
        if (!device)
        {
            if (dx11_device_)
                return S_OK;

            Microsoft::WRL::ComPtr<IDXGIFactory4> factory;
            HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
            if (FAILED(hr))
            {
                error_out = format_hr(L"CreateDXGIFactory1(interop)", hr);
                return hr;
            }
            Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
            hr = factory->EnumAdapterByLuid(adapter_luid_, IID_PPV_ARGS(&adapter));
            if (FAILED(hr))
            {
                error_out = format_hr(L"EnumAdapterByLuid(interop)", hr);
                return hr;
            }

            constexpr D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
            Microsoft::WRL::ComPtr<ID3D11Device> created;
            hr = D3D11CreateDevice(
                adapter.Get(),
                D3D_DRIVER_TYPE_UNKNOWN,
                nullptr,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                &fl,
                1,
                D3D11_SDK_VERSION,
                &created,
                nullptr,
                nullptr);
            if (FAILED(hr))
            {
                error_out = format_hr(L"D3D11CreateDevice(interop)", hr);
                return hr;
            }
            return ensure_dx11_interop(created.Get(), error_out);
        }

        if (dx11_device_.Get() == device)
            return S_OK;

        if (dx11_device_)
        {
            error_out = L"D3D11 device changed during active encoding session";
            return E_INVALIDARG;
        }

        Microsoft::WRL::ComPtr<IDXGIDevice> dxgi_dev;
        HRESULT hr = device->QueryInterface(IID_PPV_ARGS(&dxgi_dev));
        if (FAILED(hr))
        {
            error_out = format_hr(L"QueryInterface(IDXGIDevice)", hr);
            return hr;
        }
        Microsoft::WRL::ComPtr<IDXGIAdapter> dxgi_adapter;
        hr = dxgi_dev->GetAdapter(&dxgi_adapter);
        if (FAILED(hr))
        {
            error_out = format_hr(L"IDXGIDevice::GetAdapter", hr);
            return hr;
        }
        DXGI_ADAPTER_DESC ad_desc{};
        hr = dxgi_adapter->GetDesc(&ad_desc);
        if (FAILED(hr))
        {
            error_out = format_hr(L"IDXGIAdapter::GetDesc", hr);
            return hr;
        }
        if (ad_desc.AdapterLuid.HighPart != adapter_luid_.HighPart || ad_desc.AdapterLuid.LowPart != adapter_luid_.LowPart)
        {
            error_out = L"D3D11 texture adapter LUID does not match D3D12 device adapter";
            return E_INVALIDARG;
        }

        Microsoft::WRL::ComPtr<ID3D11Device> local_dx11 = device;
        Microsoft::WRL::ComPtr<ID3D11Device5> local_dx11_device5;
        hr = local_dx11.As(&local_dx11_device5);
        if (FAILED(hr))
        {
            error_out = format_hr(L"QueryInterface(ID3D11Device5)", hr);
            return hr;
        }

        Microsoft::WRL::ComPtr<ID3D11DeviceContext> ctx;
        local_dx11->GetImmediateContext(&ctx);
        Microsoft::WRL::ComPtr<ID3D11DeviceContext4> local_dx11_context4;
        hr = ctx.As(&local_dx11_context4);
        if (FAILED(hr))
        {
            error_out = format_hr(L"QueryInterface(ID3D11DeviceContext4)", hr);
            return hr;
        }

        Microsoft::WRL::ComPtr<ID3D11Fence> local_dx11_fence;
        hr = local_dx11_device5->CreateFence(0, D3D11_FENCE_FLAG_SHARED, IID_PPV_ARGS(&local_dx11_fence));
        if (FAILED(hr))
        {
            error_out = format_hr(L"ID3D11Device5::CreateFence", hr);
            return hr;
        }

        HANDLE fence_handle = nullptr;
        hr = local_dx11_fence->CreateSharedHandle(nullptr, GENERIC_ALL, nullptr, &fence_handle);
        if (FAILED(hr))
        {
            error_out = format_hr(L"ID3D11Fence::CreateSharedHandle", hr);
            return hr;
        }

        Microsoft::WRL::ComPtr<ID3D12Fence> local_dx12_shared_fence;
        hr = device_->OpenSharedHandle(fence_handle, IID_PPV_ARGS(&local_dx12_shared_fence));
        CloseHandle(fence_handle);
        if (FAILED(hr))
        {
            error_out = format_hr(L"ID3D12Device::OpenSharedHandle(fence)", hr);
            return hr;
        }

        const D3D11_TEXTURE2D_DESC tex_desc{
            .Width = width_,
            .Height = height_,
            .MipLevels = 1,
            .ArraySize = 1,
            .Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            .SampleDesc = {.Count = 1, .Quality = 0},
            .Usage = D3D11_USAGE_DEFAULT,
            .BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,
            .CPUAccessFlags = 0,
            .MiscFlags = D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_NTHANDLE
        };

        std::array<Microsoft::WRL::ComPtr<ID3D11Texture2D>, k_slot_count> local_shared_dx11;
        std::array<Microsoft::WRL::ComPtr<ID3D12Resource>, k_slot_count> local_shared_dx12;
        for (uint32_t i = 0; i < k_slot_count; ++i)
        {
            hr = local_dx11->CreateTexture2D(&tex_desc, nullptr, &local_shared_dx11[i]);
            if (FAILED(hr))
            {
                error_out = format_hr(L"ID3D11Device::CreateTexture2D(shared)", hr);
                return hr;
            }

            Microsoft::WRL::ComPtr<IDXGIResource1> res1;
            hr = local_shared_dx11[i].As(&res1);
            if (FAILED(hr))
            {
                error_out = format_hr(L"QueryInterface(IDXGIResource1)", hr);
                return hr;
            }

            HANDLE tex_handle = nullptr;
            hr = res1->CreateSharedHandle(nullptr, GENERIC_ALL, nullptr, &tex_handle);
            if (FAILED(hr))
            {
                error_out = format_hr(L"IDXGIResource1::CreateSharedHandle", hr);
                return hr;
            }

            hr = device_->OpenSharedHandle(tex_handle, IID_PPV_ARGS(&local_shared_dx12[i]));
            CloseHandle(tex_handle);
            if (FAILED(hr))
            {
                error_out = format_hr(L"ID3D12Device::OpenSharedHandle(texture)", hr);
                return hr;
            }
        }

        dx11_device_ = std::move(local_dx11);
        dx11_device5_ = std::move(local_dx11_device5);
        dx11_context4_ = std::move(local_dx11_context4);
        dx11_fence_ = std::move(local_dx11_fence);
        dx12_shared_fence_ = std::move(local_dx12_shared_fence);
        for (uint32_t i = 0; i < k_slot_count; ++i)
        {
            slots_[i].shared_bgra_dx11 = std::move(local_shared_dx11[i]);
            slots_[i].shared_bgra_dx12 = std::move(local_shared_dx12[i]);
        }

        return S_OK;
    }

    HRESULT dx12_h264_encoder::encode_dx11_texture(ID3D11Texture2D* texture, const bool reuse_previous_input, std::wstring& error_out)
    {
        if (finalized_)
            return E_UNEXPECTED;
        if (!texture && !(reuse_previous_input && last_valid_nv12_slot_ >= 0))
            return E_INVALIDARG;

        const bool can_reuse = reuse_previous_input && last_valid_nv12_slot_ >= 0;
        if (!can_reuse)
        {
            D3D11_TEXTURE2D_DESC src_desc{};
            texture->GetDesc(&src_desc);
            if (src_desc.Width != width_ || src_desc.Height != height_
                || src_desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM || src_desc.SampleDesc.Count != 1)
            {
                error_out = L"Input D3D11 texture dimensions or format do not match encoder configuration";
                return E_INVALIDARG;
            }

            Microsoft::WRL::ComPtr<ID3D11Device> src_dev;
            texture->GetDevice(&src_dev);
            if (const HRESULT hr = ensure_dx11_interop(src_dev.Get(), error_out); FAILED(hr))
                return hr;
        }

        const uint32_t slot_idx = static_cast<uint32_t>(next_slot_ % k_slot_count);
        HRESULT hr = wait_for_slot_available(slot_idx, error_out);
        if (FAILED(hr))
            return hr;

        uint32_t nv12_idx = slot_idx;
        slots_[slot_idx].shared_fence_value = 0;
        if (can_reuse)
        {
            nv12_idx = static_cast<uint32_t>(last_valid_nv12_slot_);
        }
        else
        {
            if (nv12_last_enc_fence_[slot_idx] > 0)
            {
                if (FAILED(hr = wait_fence(enc_fence_.Get(), enc_event_, nv12_last_enc_fence_[slot_idx], error_out, &wait_ticks_.encode)))
                    return hr;
            }
            if (slots_[slot_idx].vp_fence_value > 0)
            {
                if (FAILED(hr = wait_fence(vp_fence_.Get(), vp_event_, slots_[slot_idx].vp_fence_value, error_out, &wait_ticks_.convert)))
                    return hr;
            }

            dx11_context4_->CopySubresourceRegion(slots_[slot_idx].shared_bgra_dx11.Get(), 0, 0, 0, 0, texture, 0, nullptr);
            ++shared_fence_value_;
            hr = dx11_context4_->Signal(dx11_fence_.Get(), shared_fence_value_);
            if (FAILED(hr))
            {
                error_out = format_hr(L"ID3D11DeviceContext4::Signal", hr);
                return hr;
            }
            slots_[slot_idx].shared_fence_value = shared_fence_value_;
            dx11_context4_->Flush();
        }

        if (FAILED(hr = submit_frame(slot_idx, nv12_idx, !can_reuse, error_out)))
            return hr;

        if (!can_reuse)
            last_valid_nv12_slot_ = static_cast<int32_t>(slot_idx);
        ++next_slot_;
        return pump_completed(error_out);
    }

    HRESULT dx12_h264_encoder::encode_bgra_buffer(const uint8_t* bgra_data, const uint32_t stride, const bool reuse_previous_input, std::wstring& error_out)
    {
        if (finalized_)
            return E_UNEXPECTED;
        if (!bgra_data && !(reuse_previous_input && last_valid_nv12_slot_ >= 0))
            return E_INVALIDARG;

        const bool can_reuse = reuse_previous_input && last_valid_nv12_slot_ >= 0;
        if (!can_reuse)
        {
            if (stride < width_ * 4u)
            {
                error_out = L"BGRA buffer stride is smaller than frame width * 4";
                return E_INVALIDARG;
            }
            if (const HRESULT hr = ensure_dx11_interop(nullptr, error_out); FAILED(hr))
                return hr;
        }

        const uint32_t slot_idx = static_cast<uint32_t>(next_slot_ % k_slot_count);
        HRESULT hr = wait_for_slot_available(slot_idx, error_out);
        if (FAILED(hr))
            return hr;

        uint32_t nv12_idx = slot_idx;
        slots_[slot_idx].shared_fence_value = 0;
        if (can_reuse)
        {
            nv12_idx = static_cast<uint32_t>(last_valid_nv12_slot_);
        }
        else
        {
            if (nv12_last_enc_fence_[slot_idx] > 0)
            {
                if (FAILED(hr = wait_fence(enc_fence_.Get(), enc_event_, nv12_last_enc_fence_[slot_idx], error_out, &wait_ticks_.encode)))
                    return hr;
            }
            if (slots_[slot_idx].vp_fence_value > 0)
            {
                if (FAILED(hr = wait_fence(vp_fence_.Get(), vp_event_, slots_[slot_idx].vp_fence_value, error_out, &wait_ticks_.convert)))
                    return hr;
            }

            dx11_context4_->UpdateSubresource(slots_[slot_idx].shared_bgra_dx11.Get(), 0, nullptr, bgra_data, stride, 0);
            ++shared_fence_value_;
            hr = dx11_context4_->Signal(dx11_fence_.Get(), shared_fence_value_);
            if (FAILED(hr))
            {
                error_out = format_hr(L"ID3D11DeviceContext4::Signal(cpu)", hr);
                return hr;
            }
            slots_[slot_idx].shared_fence_value = shared_fence_value_;
            dx11_context4_->Flush();
        }

        if (FAILED(hr = submit_frame(slot_idx, nv12_idx, !can_reuse, error_out)))
            return hr;

        if (!can_reuse)
            last_valid_nv12_slot_ = static_cast<int32_t>(slot_idx);
        ++next_slot_;
        return pump_completed(error_out);
    }

    HRESULT dx12_h264_encoder::submit_frame(const uint32_t slot_idx, const uint32_t nv12_idx, const bool run_video_process, std::wstring& error_out)
    {
        auto& slot = slots_[slot_idx];
        HRESULT hr = S_OK;

        if (run_video_process)
        {
            hr = vp_queue_->Wait(dx12_shared_fence_.Get(), shared_fence_value_);
            if (FAILED(hr))
            {
                error_out = format_hr(L"vpQueue::Wait(sharedFence)", hr);
                return hr;
            }

            hr = slot.vp_allocator->Reset();
            if (FAILED(hr))
            {
                error_out = format_hr(L"vpAllocator::Reset", hr);
                return hr;
            }
            hr = vp_cmd_list_->Reset(slot.vp_allocator.Get());
            if (FAILED(hr))
            {
                error_out = format_hr(L"vpCmdList::Reset", hr);
                return hr;
            }

            const D3D12_RESOURCE_BARRIER pre_vp[2] = {
                make_transition(slot.shared_bgra_dx12.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_PROCESS_READ),
                make_transition(slot.nv12_input.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_PROCESS_WRITE)
            };
            vp_cmd_list_->ResourceBarrier(2, pre_vp);

            D3D12_VIDEO_PROCESS_INPUT_STREAM_ARGUMENTS vp_in_args{};
            vp_in_args.InputStream[0].pTexture2D = slot.shared_bgra_dx12.Get();
            vp_in_args.InputStream[0].Subresource = 0;
            vp_in_args.Transform.SourceRectangle = { .left = 0, .top = 0, .right = static_cast<LONG>(width_), .bottom = static_cast<LONG>(height_) };
            vp_in_args.Transform.DestinationRectangle = { .left = 0, .top = 0, .right = static_cast<LONG>(width_), .bottom = static_cast<LONG>(height_) };
            vp_in_args.Transform.Orientation = D3D12_VIDEO_PROCESS_ORIENTATION_DEFAULT;

            D3D12_VIDEO_PROCESS_OUTPUT_STREAM_ARGUMENTS vp_out_args{};
            vp_out_args.OutputStream[0].pTexture2D = slot.nv12_input.Get();
            vp_out_args.OutputStream[0].Subresource = 0;
            vp_out_args.TargetRectangle = { .left = 0, .top = 0, .right = static_cast<LONG>(encoded_width_), .bottom = static_cast<LONG>(encoded_height_) };

            vp_cmd_list_->ProcessFrames(video_processor_.Get(), &vp_out_args, 1, &vp_in_args);

            const D3D12_RESOURCE_BARRIER post_vp[2] = {
                make_transition(slot.shared_bgra_dx12.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_PROCESS_READ, D3D12_RESOURCE_STATE_COMMON),
                make_transition(slot.nv12_input.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_PROCESS_WRITE, D3D12_RESOURCE_STATE_COMMON)
            };
            vp_cmd_list_->ResourceBarrier(2, post_vp);

            hr = vp_cmd_list_->Close();
            if (FAILED(hr))
            {
                error_out = format_hr(L"vpCmdList::Close", hr);
                return hr;
            }

            ID3D12CommandList* vp_lists[] = { vp_cmd_list_.Get() };
            vp_queue_->ExecuteCommandLists(1, vp_lists);
            ++vp_fence_value_;
            hr = vp_queue_->Signal(vp_fence_.Get(), vp_fence_value_);
            if (FAILED(hr))
            {
                error_out = format_hr(L"vpQueue::Signal", hr);
                return hr;
            }
            slot.vp_fence_value = vp_fence_value_;

            hr = enc_queue_->Wait(vp_fence_.Get(), vp_fence_value_);
            if (FAILED(hr))
            {
                error_out = format_hr(L"encQueue::Wait(vpFence)", hr);
                return hr;
            }
        }

        hr = slot.enc_allocator->Reset();
        if (FAILED(hr))
        {
            error_out = format_hr(L"encAllocator::Reset", hr);
            return hr;
        }
        hr = enc_cmd_list_->Reset(slot.enc_allocator.Get());
        if (FAILED(hr))
        {
            error_out = format_hr(L"encCmdList::Reset", hr);
            return hr;
        }

        const uint32_t effective_gop = is_hevc_ ? hevc_gop_.GOPLength : h264_gop_.GOPLength;
        const bool is_idr = force_next_idr_ || frame_in_gop_ >= effective_gop;
        if (is_idr)
        {
            idr_pic_id_ = (idr_pic_id_base_ + static_cast<uint32_t>(current_frame_index_ - chunk_start_frame_index_)) & 0xFFFFu;
            force_next_idr_ = false;
            frame_in_gop_ = 0;
        }

        const uint32_t frame_num = frame_in_gop_;
        const uint32_t poc = is_hevc_ ? frame_in_gop_ : frame_in_gop_ * 2u;
        const uint32_t recon_dpb_idx = frame_in_gop_ & 1u;
        const uint32_t ref_dpb_idx = frame_in_gop_ - 1u & 1u;

        ID3D12Resource* nv12_tex = slots_[nv12_idx].nv12_input.Get();
        ID3D12Resource* recon_tex = require_texture_arrays_ ? dpb_array_.Get() : dpb_textures_[recon_dpb_idx].Get();
        const uint32_t recon_subres = require_texture_arrays_ ? recon_dpb_idx : 0u;
        ID3D12Resource* ref_tex = require_texture_arrays_ ? dpb_array_.Get() : dpb_textures_[ref_dpb_idx].Get();
        uint32_t ref_subres = require_texture_arrays_ ? ref_dpb_idx : 0u;

        std::vector<D3D12_RESOURCE_BARRIER> pre_enc;
        pre_enc.reserve(8);
        pre_enc.push_back(make_transition(nv12_tex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ));
        pre_enc.push_back(make_transition(slot.compressed_bitstream.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE));
        pre_enc.push_back(make_transition(slot.raw_metadata.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE));

        if (require_texture_arrays_)
        {
            pre_enc.push_back(make_transition(dpb_array_.Get(), recon_dpb_idx, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE));
            pre_enc.push_back(make_transition(dpb_array_.Get(), recon_dpb_idx + k_dpb_count, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE));
            if (!is_idr)
            {
                pre_enc.push_back(make_transition(dpb_array_.Get(), ref_dpb_idx, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ));
                pre_enc.push_back(make_transition(dpb_array_.Get(), ref_dpb_idx + k_dpb_count, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ));
            }
        }
        else
        {
            pre_enc.push_back(make_transition(recon_tex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE));
            if (!is_idr)
                pre_enc.push_back(make_transition(ref_tex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ));
        }

        enc_cmd_list_->ResourceBarrier(static_cast<UINT>(pre_enc.size()), pre_enc.data());

        D3D12_VIDEO_ENCODER_REFERENCE_PICTURE_DESCRIPTOR_H264 ref_desc_h264{};
        D3D12_VIDEO_ENCODER_REFERENCE_PICTURE_DESCRIPTOR_HEVC ref_desc_hevc{};
        UINT list0_ref_index = 0;

        D3D12_VIDEO_ENCODER_PICTURE_CONTROL_CODEC_DATA_H264 pic_h264{};
        D3D12_VIDEO_ENCODER_PICTURE_CONTROL_CODEC_DATA_HEVC pic_hevc{};

        D3D12_VIDEO_ENCODER_ENCODEFRAME_INPUT_ARGUMENTS in_args{};
        in_args.SequenceControlDesc.Flags = D3D12_VIDEO_ENCODER_SEQUENCE_CONTROL_FLAG_NONE;
        in_args.SequenceControlDesc.IntraRefreshConfig = { .Mode = D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE_NONE, .IntraRefreshDuration = 0 };
        in_args.SequenceControlDesc.RateControl.Mode = rate_control_mode_;
        in_args.SequenceControlDesc.RateControl.Flags = rate_control_flags_;
        in_args.SequenceControlDesc.RateControl.TargetFrameRate = { .Numerator = fps_num_, .Denominator = fps_den_ };
        if (use_rate_control_ext1_)
        {
            if (rate_control_mode_ == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR)
            {
                in_args.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(vbr1_config_);
                in_args.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_VBR1 = &vbr1_config_;
            }
            else if (rate_control_mode_ == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR)
            {
                in_args.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(cbr1_config_);
                in_args.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_CBR1 = &cbr1_config_;
            }
            else
            {
                in_args.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(cqp1_config_);
                in_args.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_CQP1 = &cqp1_config_;
            }
        }
        else if (rate_control_mode_ == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR)
        {
            in_args.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(vbr_config_);
            in_args.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_VBR = &vbr_config_;
        }
        else if (rate_control_mode_ == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR)
        {
            in_args.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(cbr_config_);
            in_args.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_CBR = &cbr_config_;
        }
        else
        {
            in_args.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(cqp_config_);
            in_args.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_CQP = &cqp_config_;
        }
        in_args.SequenceControlDesc.PictureTargetResolution = { .Width = encoded_width_, .Height = encoded_height_ };
        in_args.SequenceControlDesc.SelectedLayoutMode = D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE_FULL_FRAME;

        if (is_hevc_)
        {
            in_args.SequenceControlDesc.CodecGopSequence.DataSize = sizeof(hevc_gop_);
            in_args.SequenceControlDesc.CodecGopSequence.pHEVCGroupOfPictures = &hevc_gop_;

            pic_hevc.Flags = D3D12_VIDEO_ENCODER_PICTURE_CONTROL_CODEC_DATA_HEVC_FLAG_NONE;
            pic_hevc.FrameType = is_idr ? D3D12_VIDEO_ENCODER_FRAME_TYPE_HEVC_IDR_FRAME : D3D12_VIDEO_ENCODER_FRAME_TYPE_HEVC_P_FRAME;
            pic_hevc.slice_pic_parameter_set_id = 0;
            pic_hevc.PictureOrderCountNumber = poc;
            pic_hevc.TemporalLayerIndex = 0;

            if (!is_idr)
            {
                ref_desc_hevc = {
                    .ReconstructedPictureResourceIndex = 0,
                    .IsRefUsedByCurrentPic = TRUE,
                    .IsLongTermReference = FALSE,
                    .PictureOrderCountNumber = prev_poc_,
                    .TemporalLayerIndex = 0
                };

                pic_hevc.List0ReferenceFramesCount = 1;
                pic_hevc.pList0ReferenceFrames = &list0_ref_index;
                pic_hevc.ReferenceFramesReconPictureDescriptorsCount = 1;
                pic_hevc.pReferenceFramesReconPictureDescriptors = &ref_desc_hevc;

                in_args.PictureControlDesc.ReferenceFrames.NumTexture2Ds = 1;
                in_args.PictureControlDesc.ReferenceFrames.ppTexture2Ds = &ref_tex;
                in_args.PictureControlDesc.ReferenceFrames.pSubresources = &ref_subres;
            }

            in_args.PictureControlDesc.PictureControlCodecData.DataSize = sizeof(pic_hevc);
            in_args.PictureControlDesc.PictureControlCodecData.pHEVCPicData = &pic_hevc;
        }
        else
        {
            in_args.SequenceControlDesc.CodecGopSequence.DataSize = sizeof(h264_gop_);
            in_args.SequenceControlDesc.CodecGopSequence.pH264GroupOfPictures = &h264_gop_;

            pic_h264.Flags = D3D12_VIDEO_ENCODER_PICTURE_CONTROL_CODEC_DATA_H264_FLAG_NONE;
            pic_h264.FrameType = is_idr ? D3D12_VIDEO_ENCODER_FRAME_TYPE_H264_IDR_FRAME : D3D12_VIDEO_ENCODER_FRAME_TYPE_H264_P_FRAME;
            pic_h264.pic_parameter_set_id = 0;
            pic_h264.idr_pic_id = is_idr ? idr_pic_id_ : 0u;
            pic_h264.PictureOrderCountNumber = poc;
            pic_h264.FrameDecodingOrderNumber = frame_num;
            pic_h264.TemporalLayerIndex = 0;

            if (!is_idr)
            {
                ref_desc_h264 = {
                    .ReconstructedPictureResourceIndex = 0,
                    .IsLongTermReference = FALSE,
                    .LongTermPictureIdx = 0,
                    .PictureOrderCountNumber = prev_poc_,
                    .FrameDecodingOrderNumber = prev_frame_num_,
                    .TemporalLayerIndex = 0
                };

                pic_h264.List0ReferenceFramesCount = 1;
                pic_h264.pList0ReferenceFrames = &list0_ref_index;
                pic_h264.ReferenceFramesReconPictureDescriptorsCount = 1;
                pic_h264.pReferenceFramesReconPictureDescriptors = &ref_desc_h264;

                in_args.PictureControlDesc.ReferenceFrames.NumTexture2Ds = 1;
                in_args.PictureControlDesc.ReferenceFrames.ppTexture2Ds = &ref_tex;
                in_args.PictureControlDesc.ReferenceFrames.pSubresources = &ref_subres;
            }

            in_args.PictureControlDesc.PictureControlCodecData.DataSize = sizeof(pic_h264);
            in_args.PictureControlDesc.PictureControlCodecData.pH264PicData = &pic_h264;
        }

        in_args.PictureControlDesc.IntraRefreshFrameIndex = 0;
        in_args.PictureControlDesc.Flags = D3D12_VIDEO_ENCODER_PICTURE_CONTROL_FLAG_USED_AS_REFERENCE_PICTURE;
        in_args.pInputFrame = nv12_tex;
        in_args.InputFrameSubresource = 0;
        in_args.CurrentFrameBitstreamMetadataSize = 0;

        D3D12_VIDEO_ENCODER_ENCODEFRAME_OUTPUT_ARGUMENTS out_args{};
        out_args.Bitstream.pBuffer = slot.compressed_bitstream.Get();
        out_args.Bitstream.FrameStartOffset = 0;
        out_args.ReconstructedPicture.pReconstructedPicture = recon_tex;
        out_args.ReconstructedPicture.ReconstructedPictureSubresource = recon_subres;
        out_args.EncoderOutputMetadata.pBuffer = slot.raw_metadata.Get();
        out_args.EncoderOutputMetadata.Offset = 0;

        enc_cmd_list_->EncodeFrame(video_encoder_.Get(), video_encoder_heap_.Get(), &in_args, &out_args);

        const auto meta_to_read = make_transition(
            slot.raw_metadata.Get(),
            D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
            D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE,
            D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ);
        enc_cmd_list_->ResourceBarrier(1, &meta_to_read);

        D3D12_VIDEO_ENCODER_RESOLVE_METADATA_INPUT_ARGUMENTS resolve_in{};
        if (is_hevc_)
        {
            resolve_in.EncoderCodec = D3D12_VIDEO_ENCODER_CODEC_HEVC;
            resolve_in.EncoderProfile.DataSize = sizeof(hevc_profile_);
            resolve_in.EncoderProfile.pHEVCProfile = &hevc_profile_;
        }
        else
        {
            resolve_in.EncoderCodec = D3D12_VIDEO_ENCODER_CODEC_H264;
            resolve_in.EncoderProfile.DataSize = sizeof(h264_profile_);
            resolve_in.EncoderProfile.pH264Profile = &h264_profile_;
        }
        resolve_in.EncoderInputFormat = DXGI_FORMAT_NV12;
        resolve_in.EncodedPictureEffectiveResolution = { .Width = encoded_width_, .Height = encoded_height_ };
        resolve_in.HWLayoutMetadata.pBuffer = slot.raw_metadata.Get();
        resolve_in.HWLayoutMetadata.Offset = 0;

        D3D12_VIDEO_ENCODER_RESOLVE_METADATA_OUTPUT_ARGUMENTS resolve_out{};
        resolve_out.ResolvedLayoutMetadata.pBuffer = slot.resolved_metadata.Get();
        resolve_out.ResolvedLayoutMetadata.Offset = 0;

        enc_cmd_list_->ResolveEncoderOutputMetadata(&resolve_in, &resolve_out);

        std::vector<D3D12_RESOURCE_BARRIER> post_enc;
        post_enc.reserve(8);
        post_enc.push_back(make_transition(nv12_tex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATE_COMMON));
        post_enc.push_back(make_transition(slot.compressed_bitstream.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE, D3D12_RESOURCE_STATE_COMMON));
        post_enc.push_back(make_transition(slot.raw_metadata.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATE_COMMON));

        if (require_texture_arrays_)
        {
            post_enc.push_back(make_transition(dpb_array_.Get(), recon_dpb_idx, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE, D3D12_RESOURCE_STATE_COMMON));
            post_enc.push_back(make_transition(dpb_array_.Get(), recon_dpb_idx + k_dpb_count, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE, D3D12_RESOURCE_STATE_COMMON));
            if (!is_idr)
            {
                post_enc.push_back(make_transition(dpb_array_.Get(), ref_dpb_idx, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATE_COMMON));
                post_enc.push_back(make_transition(dpb_array_.Get(), ref_dpb_idx + k_dpb_count, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATE_COMMON));
            }
        }
        else
        {
            post_enc.push_back(make_transition(recon_tex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE, D3D12_RESOURCE_STATE_COMMON));
            if (!is_idr)
                post_enc.push_back(make_transition(ref_tex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATE_COMMON));
        }

        enc_cmd_list_->ResourceBarrier(static_cast<UINT>(post_enc.size()), post_enc.data());

        hr = enc_cmd_list_->Close();
        if (FAILED(hr))
        {
            error_out = format_hr(L"encCmdList::Close", hr);
            return hr;
        }

        ID3D12CommandList* enc_lists[] = { enc_cmd_list_.Get() };
        enc_queue_->ExecuteCommandLists(1, enc_lists);
        ++enc_fence_value_;
        hr = enc_queue_->Signal(enc_fence_.Get(), enc_fence_value_);
        if (FAILED(hr))
        {
            error_out = format_hr(L"encQueue::Signal", hr);
            return hr;
        }

        nv12_last_enc_fence_[nv12_idx] = enc_fence_value_;
        slot.frame_index = current_frame_index_;
        slot.is_idr = is_idr;
        slot.enc_fence_value = enc_fence_value_;
        slot.pending_encode = true;
        encode_order_.push_back(slot_idx);

        prev_frame_num_ = frame_num;
        prev_poc_ = poc;
        ++frame_in_gop_;
        ++current_frame_index_;
        ++total_frames_;
        return S_OK;
    }

    HRESULT dx12_h264_encoder::pump_completed(std::wstring& error_out)
    {
        while (!copy_order_.empty())
        {
            const uint64_t completed = copy_fence_->GetCompletedValue();
            if (completed == UINT64_MAX)
            {
                const HRESULT reason = device_ ? device_->GetDeviceRemovedReason() : DXGI_ERROR_DEVICE_REMOVED;
                error_out = format_hr(L"D3D12 device removed (copy fence)", FAILED(reason) ? reason : DXGI_ERROR_DEVICE_REMOVED);
                return FAILED(reason) ? reason : DXGI_ERROR_DEVICE_REMOVED;
            }
            if (const uint32_t idx = copy_order_.front(); completed < slots_[idx].copy_fence_value)
                break;
            if (const HRESULT hr = flush_next_copy(error_out); FAILED(hr))
                return hr;
        }

        while (!encode_order_.empty())
        {
            const uint64_t completed = enc_fence_->GetCompletedValue();
            if (completed == UINT64_MAX)
            {
                const HRESULT reason = device_ ? device_->GetDeviceRemovedReason() : DXGI_ERROR_DEVICE_REMOVED;
                error_out = format_hr(L"D3D12 device removed (encode fence)", FAILED(reason) ? reason : DXGI_ERROR_DEVICE_REMOVED);
                return FAILED(reason) ? reason : DXGI_ERROR_DEVICE_REMOVED;
            }
            if (const uint32_t idx = encode_order_.front(); completed < slots_[idx].enc_fence_value)
                break;
            if (const HRESULT hr = flush_next_encode(error_out); FAILED(hr))
                return hr;
        }

        return S_OK;
    }

    HRESULT dx12_h264_encoder::wait_for_slot_available(const uint32_t slot_idx, std::wstring& error_out)
    {
        while (slots_[slot_idx].pending_copy)
        {
            if (const HRESULT hr = flush_next_copy(error_out); FAILED(hr))
                return hr;
        }

        while (slots_[slot_idx].pending_encode)
        {
            if (const HRESULT hr = flush_next_encode(error_out); FAILED(hr))
                return hr;
            while (slots_[slot_idx].pending_copy)
            {
                if (const HRESULT hr = flush_next_copy(error_out); FAILED(hr))
                    return hr;
            }
        }

        return S_OK;
    }

    HRESULT dx12_h264_encoder::flush_next_encode(std::wstring& error_out)
    {
        if (encode_order_.empty())
            return S_OK;

        const uint32_t slot_idx = encode_order_.front();
        encode_order_.pop_front();
        auto& slot = slots_[slot_idx];
        slot.pending_encode = false;

        HRESULT hr = wait_fence(dx12_shared_fence_.Get(), shared_event_, slot.shared_fence_value, error_out, &wait_ticks_.render);
        if (FAILED(hr))
            return hr;
        hr = wait_fence(vp_fence_.Get(), vp_event_, slot.vp_fence_value, error_out, &wait_ticks_.convert);
        if (FAILED(hr))
            return hr;
        hr = wait_fence(enc_fence_.Get(), enc_event_, slot.enc_fence_value, error_out, &wait_ticks_.encode);
        if (FAILED(hr))
            return hr;

        const D3D12_RANGE read_range{ .Begin = 0, .End = resolved_metadata_buffer_size_ };
        void* mapped = nullptr;
        hr = slot.resolved_metadata->Map(0, &read_range, &mapped);
        if (FAILED(hr))
        {
            error_out = format_hr(L"resolvedMetadata::Map", hr);
            return hr;
        }

        D3D12_VIDEO_ENCODER_OUTPUT_METADATA meta{};
        slot.subregion_ranges.clear();
        uint64_t end_offset = 0;
        bool subregion_overflow = false;
        {
            scoped_unmap unmap_guard{ slot.resolved_metadata.Get() };
            std::memcpy(&meta, mapped, sizeof(meta));

            if (meta.EncodeErrorFlags == 0)
            {
                if (meta.WrittenSubregionsCount > max_subregions_)
                {
                    subregion_overflow = true;
                }
                else
                {
                    const auto* subs = reinterpret_cast<const D3D12_VIDEO_ENCODER_FRAME_SUBREGION_METADATA*>(
                        static_cast<const uint8_t*>(mapped) + sizeof(D3D12_VIDEO_ENCODER_OUTPUT_METADATA));
                    uint64_t cursor = 0;
                    for (uint64_t i = 0; i < meta.WrittenSubregionsCount; ++i)
                    {
                        if (subs[i].bSize > subs[i].bStartOffset)
                        {
                            const uint64_t payload_offset = cursor + subs[i].bStartOffset;
                            const uint64_t payload_size = subs[i].bSize - subs[i].bStartOffset;
                            slot.subregion_ranges.emplace_back(payload_offset, payload_size);
                        }
                        cursor += subs[i].bSize;
                    }
                    end_offset = std::max(cursor, meta.EncodedBitstreamWrittenBytesCount);
                    if (slot.subregion_ranges.empty() && meta.EncodedBitstreamWrittenBytesCount > 0)
                        slot.subregion_ranges.emplace_back(0, meta.EncodedBitstreamWrittenBytesCount);
                }
            }
        }

        if (meta.EncodeErrorFlags != 0)
        {
            error_out = std::format(L"D3D12 EncodeFrame reported error flags 0x{:X}", meta.EncodeErrorFlags);
            return E_FAIL;
        }

        if (subregion_overflow)
        {
            error_out = L"D3D12 EncodeFrame emitted more subregions than negotiated max_subregions";
            return E_UNEXPECTED;
        }

        if (end_offset > bitstream_buffer_size_)
        {
            error_out = L"Encoded bitstream exceeded allocated buffer capacity";
            return E_OUTOFMEMORY;
        }

        slot.copy_bytes = end_offset;
        slot.written_subregions = slot.subregion_ranges.size();

        if (end_offset == 0 || slot.subregion_ranges.empty())
        {
            error_out = L"D3D12 EncodeFrame produced an empty bitstream";
            return E_FAIL;
        }

        hr = slot.copy_allocator->Reset();
        if (FAILED(hr))
        {
            error_out = format_hr(L"copyAllocator::Reset", hr);
            return hr;
        }
        hr = copy_cmd_list_->Reset(slot.copy_allocator.Get(), nullptr);
        if (FAILED(hr))
        {
            error_out = format_hr(L"copyCmdList::Reset", hr);
            return hr;
        }

        copy_cmd_list_->CopyBufferRegion(slot.bitstream_readback.Get(), 0, slot.compressed_bitstream.Get(), 0, end_offset);

        hr = copy_cmd_list_->Close();
        if (FAILED(hr))
        {
            error_out = format_hr(L"copyCmdList::Close", hr);
            return hr;
        }

        ID3D12CommandList* copy_lists[] = { copy_cmd_list_.Get() };
        copy_queue_->ExecuteCommandLists(1, copy_lists);
        ++copy_fence_value_;
        hr = copy_queue_->Signal(copy_fence_.Get(), copy_fence_value_);
        if (FAILED(hr))
        {
            error_out = format_hr(L"copyQueue::Signal", hr);
            return hr;
        }

        slot.copy_fence_value = copy_fence_value_;
        slot.pending_copy = true;
        copy_order_.push_back(slot_idx);
        return S_OK;
    }

    HRESULT dx12_h264_encoder::flush_next_copy(std::wstring& error_out)
    {
        if (copy_order_.empty())
            return S_OK;

        const uint32_t slot_idx = copy_order_.front();
        copy_order_.pop_front();
        auto& slot = slots_[slot_idx];
        slot.pending_copy = false;

        HRESULT hr = wait_fence(copy_fence_.Get(), copy_event_, slot.copy_fence_value, error_out, &wait_ticks_.readback);
        if (FAILED(hr))
            return hr;

        const D3D12_RANGE read_range{ .Begin = 0, .End = slot.copy_bytes };
        void* mapped = nullptr;
        hr = slot.bitstream_readback->Map(0, &read_range, &mapped);
        if (FAILED(hr))
        {
            error_out = format_hr(L"bitstreamReadback::Map", hr);
            return hr;
        }

        {
            scoped_unmap unmap_guard{ slot.bitstream_readback.Get() };
            const auto* base = static_cast<const uint8_t*>(mapped);
            if (slot.subregion_ranges.size() == 1)
            {
                const auto [offset, size] = slot.subregion_ranges[0];
                if (packet_callback_)
                {
                    LARGE_INTEGER callback_start{};
                    QueryPerformanceCounter(&callback_start);
                    packet_callback_(packet_user_data_, slot.frame_index, slot.is_idr ? 1 : 0, base + offset, static_cast<uint32_t>(size));
                    LARGE_INTEGER callback_end{};
                    QueryPerformanceCounter(&callback_end);
                    wait_ticks_.callback += static_cast<uint64_t>(callback_end.QuadPart - callback_start.QuadPart);
                    hr = S_OK;
                }
                else
                {
                    hr = muxer_.write_video_frame(base + offset, size, slot.frame_index, slot.is_idr, error_out);
                }
            }
            else
            {
                nal_scratch_.clear();
                for (const auto& [offset, size] : slot.subregion_ranges)
                    nal_scratch_.insert(nal_scratch_.end(), base + offset, base + offset + size);
                if (packet_callback_)
                {
                    LARGE_INTEGER callback_start{};
                    QueryPerformanceCounter(&callback_start);
                    packet_callback_(packet_user_data_, slot.frame_index, slot.is_idr ? 1 : 0, nal_scratch_.data(), static_cast<uint32_t>(nal_scratch_.size()));
                    LARGE_INTEGER callback_end{};
                    QueryPerformanceCounter(&callback_end);
                    wait_ticks_.callback += static_cast<uint64_t>(callback_end.QuadPart - callback_start.QuadPart);
                    hr = S_OK;
                }
                else
                {
                    hr = muxer_.write_video_frame(nal_scratch_.data(), nal_scratch_.size(), slot.frame_index, slot.is_idr, error_out);
                }
            }
        }
        return hr;
    }

    HRESULT dx12_h264_encoder::write_audio_float(const float* samples, const uint32_t sample_count, std::wstring& error_out)
    {
        return muxer_.write_audio_float(samples, sample_count, error_out);
    }

    HRESULT dx12_h264_encoder::write_audio_aac(const uint8_t* data, const uint32_t size, const uint32_t sample_frames, std::wstring& error_out)
    {
        return muxer_.write_audio_aac(data, size, sample_frames, error_out);
    }

    HRESULT dx12_h264_encoder::finalize(std::wstring& error_out)
    {
        if (finalized_)
            return S_OK;
        finalized_ = true;

        HRESULT first_hr = flush_chunk(error_out);

        if (vp_fence_ && vp_fence_value_ > 0)
        {
            if (const HRESULT hr = wait_fence(vp_fence_.Get(), vp_event_, vp_fence_value_, error_out); FAILED(hr) && SUCCEEDED(first_hr))
                first_hr = hr;
        }
        if (enc_fence_ && enc_fence_value_ > 0)
        {
            if (const HRESULT hr = wait_fence(enc_fence_.Get(), enc_event_, enc_fence_value_, error_out); FAILED(hr) && SUCCEEDED(first_hr))
                first_hr = hr;
        }
        if (copy_fence_ && copy_fence_value_ > 0)
        {
            if (const HRESULT hr = wait_fence(copy_fence_.Get(), copy_event_, copy_fence_value_, error_out); FAILED(hr) && SUCCEEDED(first_hr))
                first_hr = hr;
        }

        if (packet_callback_)
            return first_hr;

        const HRESULT mux_hr = muxer_.finalize(error_out);
        return FAILED(first_hr) ? first_hr : mux_hr;
    }

    bool dx12_h264_encoder::get_wait_stats(fve_encoder_wait_stats& out_stats) const
    {
        LARGE_INTEGER frequency{};
        if (!QueryPerformanceFrequency(&frequency) || frequency.QuadPart <= 0)
            return false;

        const auto to_us = [&](const uint64_t ticks) {
            const auto freq = static_cast<uint64_t>(frequency.QuadPart);
            return ticks / freq * 1'000'000ull + ticks % freq * 1'000'000ull / freq;
        };
        out_stats.render_wait_us = to_us(wait_ticks_.render);
        out_stats.convert_wait_us = to_us(wait_ticks_.convert);
        out_stats.encode_wait_us = to_us(wait_ticks_.encode);
        out_stats.readback_wait_us = to_us(wait_ticks_.readback);
        out_stats.callback_us = to_us(wait_ticks_.callback);
        return true;
    }

    HRESULT dx12_h264_encoder::wait_fence(ID3D12Fence* fence, HANDLE const event_handle, const uint64_t value, std::wstring& error_out, uint64_t* const blocked_ticks)
    {
        if (!fence || value == 0)
            return S_OK;
        const uint64_t completed = fence->GetCompletedValue();
        if (completed == UINT64_MAX)
        {
            error_out = L"D3D12 device was removed while waiting for fence";
            return DXGI_ERROR_DEVICE_REMOVED;
        }
        if (completed >= value)
            return S_OK;

        if (const HRESULT hr = fence->SetEventOnCompletion(value, event_handle); FAILED(hr))
        {
            error_out = format_hr(L"ID3D12Fence::SetEventOnCompletion", hr);
            return hr;
        }

        LARGE_INTEGER wait_start{};
        QueryPerformanceCounter(&wait_start);
        const DWORD wait_result = WaitForSingleObject(event_handle, 30000);
        if (blocked_ticks)
        {
            LARGE_INTEGER wait_end{};
            QueryPerformanceCounter(&wait_end);
            *blocked_ticks += static_cast<uint64_t>(wait_end.QuadPart - wait_start.QuadPart);
        }
        if (wait_result == WAIT_TIMEOUT)
        {
            error_out = L"Timed out waiting for D3D12 fence";
            return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        }
        if (wait_result != WAIT_OBJECT_0)
        {
            const HRESULT hr = HRESULT_FROM_WIN32(GetLastError());
            error_out = format_hr(L"WaitForSingleObject(D3D12 fence)", hr);
            return FAILED(hr) ? hr : E_FAIL;
        }

        if (fence->GetCompletedValue() == UINT64_MAX)
        {
            error_out = L"D3D12 device was removed while waiting for fence";
            return DXGI_ERROR_DEVICE_REMOVED;
        }

        return S_OK;
    }

    void dx12_h264_encoder::cleanup()
    {
        std::wstring ignored;
        if (vp_fence_ && vp_fence_value_ > 0 && vp_event_)
            static_cast<void>(wait_fence(vp_fence_.Get(), vp_event_, vp_fence_value_, ignored));
        if (enc_fence_ && enc_fence_value_ > 0 && enc_event_)
            static_cast<void>(wait_fence(enc_fence_.Get(), enc_event_, enc_fence_value_, ignored));
        if (copy_fence_ && copy_fence_value_ > 0 && copy_event_)
            static_cast<void>(wait_fence(copy_fence_.Get(), copy_event_, copy_fence_value_, ignored));

        for (auto& slot : slots_)
            slot = {};

        dx12_shared_fence_.Reset();
        dx11_fence_.Reset();
        dx11_context4_.Reset();
        dx11_device5_.Reset();
        dx11_device_.Reset();

        for (auto& tex : dpb_textures_)
            tex.Reset();
        dpb_array_.Reset();

        video_encoder_heap_.Reset();
        video_encoder_.Reset();
        video_processor_.Reset();
        copy_cmd_list_.Reset();
        enc_cmd_list_.Reset();
        vp_cmd_list_.Reset();
        copy_queue_.Reset();
        enc_queue_.Reset();
        vp_queue_.Reset();
        copy_fence_.Reset();
        enc_fence_.Reset();
        vp_fence_.Reset();
        video_device_.Reset();
        device_.Reset();

        if (vp_event_)
        {
            CloseHandle(vp_event_);
            vp_event_ = nullptr;
        }
        if (enc_event_)
        {
            CloseHandle(enc_event_);
            enc_event_ = nullptr;
        }
        if (copy_event_)
        {
            CloseHandle(copy_event_);
            copy_event_ = nullptr;
        }
        if (shared_event_)
        {
            CloseHandle(shared_event_);
            shared_event_ = nullptr;
        }
    }
}
