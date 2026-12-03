#include "d3d12_h264_encoder.h"
#include "h264_headers.h"

#include <algorithm>
#include <cstring>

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

        uint64_t AlignUp(uint64_t value, uint64_t alignment) noexcept
        {
            if (alignment <= 1)
                return value;
            return (value + alignment - 1) & ~(alignment - 1);
        }

        uint32_t LevelEnumToIdc(D3D12_VIDEO_ENCODER_LEVELS_H264 level) noexcept
        {
            switch (level)
            {
            case D3D12_VIDEO_ENCODER_LEVELS_H264_1: return 10;
            case D3D12_VIDEO_ENCODER_LEVELS_H264_1b: return 11;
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
            default: return 42;
            }
        }

        uint32_t ProfileEnumToIdc(D3D12_VIDEO_ENCODER_PROFILE_H264 profile) noexcept
        {
            switch (profile)
            {
            case D3D12_VIDEO_ENCODER_PROFILE_H264_MAIN: return 77;
            case D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH: return 100;
            case D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH_10: return 110;
            default: return 100;
            }
        }

        D3D12_HEAP_PROPERTIES MakeHeapProps(D3D12_HEAP_TYPE type) noexcept
        {
            D3D12_HEAP_PROPERTIES props{};
            props.Type = type;
            props.CPUPageProperty = D3D12_CPU_PAGE_PROPERTY_UNKNOWN;
            props.MemoryPoolPreference = D3D12_MEMORY_POOL_UNKNOWN;
            props.CreationNodeMask = 1;
            props.VisibleNodeMask = 1;
            return props;
        }

        D3D12_RESOURCE_DESC MakeBufferDesc(uint64_t size) noexcept
        {
            D3D12_RESOURCE_DESC desc{};
            desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
            desc.Alignment = 0;
            desc.Width = size;
            desc.Height = 1;
            desc.DepthOrArraySize = 1;
            desc.MipLevels = 1;
            desc.Format = DXGI_FORMAT_UNKNOWN;
            desc.SampleDesc = { 1, 0 };
            desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
            desc.Flags = D3D12_RESOURCE_FLAG_NONE;
            return desc;
        }

        D3D12_RESOURCE_DESC MakeTexture2DDesc(
            DXGI_FORMAT format,
            uint32_t width,
            uint32_t height,
            uint16_t arraySize,
            D3D12_RESOURCE_FLAGS flags) noexcept
        {
            D3D12_RESOURCE_DESC desc{};
            desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
            desc.Alignment = 0;
            desc.Width = width;
            desc.Height = height;
            desc.DepthOrArraySize = arraySize;
            desc.MipLevels = 1;
            desc.Format = format;
            desc.SampleDesc = { 1, 0 };
            desc.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
            desc.Flags = flags;
            return desc;
        }

        D3D12_RESOURCE_BARRIER MakeTransition(
            ID3D12Resource* resource,
            uint32_t subresource,
            D3D12_RESOURCE_STATES before,
            D3D12_RESOURCE_STATES after) noexcept
        {
            D3D12_RESOURCE_BARRIER barrier{};
            barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
            barrier.Flags = D3D12_RESOURCE_BARRIER_FLAG_NONE;
            barrier.Transition.pResource = resource;
            barrier.Transition.Subresource = subresource;
            barrier.Transition.StateBefore = before;
            barrier.Transition.StateAfter = after;
            return barrier;
        }

        HRESULT ResolveAdapterAndCreateD3D12(
            ID3D11Device* d3d11Device,
            Microsoft::WRL::ComPtr<IDXGIAdapter1>& adapterOut,
            Microsoft::WRL::ComPtr<ID3D12Device>& deviceOut,
            Microsoft::WRL::ComPtr<ID3D12VideoDevice3>& videoDeviceOut,
            LUID& luidOut,
            std::wstring& adapterNameOut,
            std::wstring& errorOut)
        {
            Microsoft::WRL::ComPtr<IDXGIFactory4> factory;
            HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateDXGIFactory1", hr);
                return hr;
            }

            if (d3d11Device)
            {
                Microsoft::WRL::ComPtr<IDXGIDevice> dxgiDevice;
                hr = d3d11Device->QueryInterface(IID_PPV_ARGS(&dxgiDevice));
                if (FAILED(hr))
                {
                    errorOut = FormatHr(L"ID3D11Device::QueryInterface(IDXGIDevice)", hr);
                    return hr;
                }

                Microsoft::WRL::ComPtr<IDXGIAdapter> dxgiAdapter;
                hr = dxgiDevice->GetAdapter(&dxgiAdapter);
                if (FAILED(hr))
                {
                    errorOut = FormatHr(L"IDXGIDevice::GetAdapter", hr);
                    return hr;
                }

                DXGI_ADAPTER_DESC desc{};
                hr = dxgiAdapter->GetDesc(&desc);
                if (FAILED(hr))
                {
                    errorOut = FormatHr(L"IDXGIAdapter::GetDesc", hr);
                    return hr;
                }

                luidOut = desc.AdapterLuid;
                adapterNameOut = desc.Description;
                hr = factory->EnumAdapterByLuid(luidOut, IID_PPV_ARGS(&adapterOut));
                if (FAILED(hr))
                {
                    errorOut = FormatHr(L"EnumAdapterByLuid", hr);
                    return hr;
                }
            }
            else
            {
                for (UINT i = 0; factory->EnumAdapters1(i, &adapterOut) != DXGI_ERROR_NOT_FOUND; ++i)
                {
                    DXGI_ADAPTER_DESC1 desc{};
                    if (SUCCEEDED(adapterOut->GetDesc1(&desc)) && (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) == 0)
                    {
                        luidOut = desc.AdapterLuid;
                        adapterNameOut = desc.Description;
                        break;
                    }
                    adapterOut.Reset();
                }

                if (!adapterOut)
                {
                    errorOut = L"No hardware DXGI adapter found";
                    return DXGI_ERROR_NOT_FOUND;
                }
            }

            hr = D3D12CreateDevice(adapterOut.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&deviceOut));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"D3D12CreateDevice", hr);
                return hr;
            }

            hr = deviceOut.As(&videoDeviceOut);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"QueryInterface(ID3D12VideoDevice3)", hr);
                return hr;
            }

            return S_OK;
        }

        struct NegotiatedEncoderCaps
        {
            D3D12_VIDEO_ENCODER_PROFILE_H264 profile = D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH;
            D3D12_VIDEO_ENCODER_LEVELS_H264 level = D3D12_VIDEO_ENCODER_LEVELS_H264_42;
            D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264 codecConfig{};
            D3D12_VIDEO_ENCODER_SEQUENCE_GOP_STRUCTURE_H264 gop{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE rateControlMode = D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR;
            D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAGS rateControlFlags = D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_NONE;
            bool useRateControlExt1 = false;
            D3D12_VIDEO_ENCODER_RATE_CONTROL_VBR vbr{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR cbr{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP cqp{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_VBR1 vbr1{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR1 cbr1{};
            D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP1 cqp1{};
            D3D12_VIDEO_ENCODER_VALIDATION_FLAGS validationFlags = D3D12_VIDEO_ENCODER_VALIDATION_FLAG_NONE;
            D3D12_VIDEO_ENCODER_SUPPORT_FLAGS supportFlags = D3D12_VIDEO_ENCODER_SUPPORT_FLAG_NONE;
            uint32_t maxDpbCapacity = 0;
            uint32_t maxSubregions = 1;
            uint32_t bitstreamAlignment = 1;
            uint32_t metadataAlignment = 1;
            uint32_t maxMetadataSize = 0;
            DXGI_COLOR_SPACE_TYPE nv12ColorSpace = DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709;
        };

        HRESULT NegotiateCapabilities(
            ID3D12VideoDevice3* videoDevice,
            uint32_t width,
            uint32_t height,
            uint32_t fpsNum,
            uint32_t fpsDen,
            uint32_t gopLength,
            uint64_t targetBitrate,
            uint64_t peakBitrate,
            uint32_t qp,
            NegotiatedEncoderCaps& caps,
            std::wstring& errorOut)
        {
            D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC codecFeat{};
            codecFeat.Codec = D3D12_VIDEO_ENCODER_CODEC_H264;
            HRESULT hr = videoDevice->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_CODEC, &codecFeat, sizeof(codecFeat));
            if (FAILED(hr) || !codecFeat.IsSupported)
            {
                errorOut = L"D3D12 H.264 video encoding is not supported";
                return FAILED(hr) ? hr : E_NOTIMPL;
            }

            D3D12_VIDEO_ENCODER_PROFILE_H264 preferredProfiles[] = {
                D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH,
                D3D12_VIDEO_ENCODER_PROFILE_H264_MAIN
            };

            bool foundProfile = false;
            D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_H264 cfgSupport{};
            D3D12_VIDEO_ENCODER_CODEC_PICTURE_CONTROL_SUPPORT_H264 picSupport{};

            for (auto candidate : preferredProfiles)
            {
                D3D12_FEATURE_DATA_VIDEO_ENCODER_INPUT_FORMAT fmtFeat{};
                fmtFeat.Codec = D3D12_VIDEO_ENCODER_CODEC_H264;
                fmtFeat.Profile.DataSize = sizeof(candidate);
                fmtFeat.Profile.pH264Profile = &candidate;
                fmtFeat.Format = DXGI_FORMAT_NV12;
                if (FAILED(videoDevice->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_INPUT_FORMAT, &fmtFeat, sizeof(fmtFeat))) || !fmtFeat.IsSupported)
                    continue;

                D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT cfgFeat{};
                cfgFeat.Codec = D3D12_VIDEO_ENCODER_CODEC_H264;
                cfgFeat.Profile.DataSize = sizeof(candidate);
                cfgFeat.Profile.pH264Profile = &candidate;
                cfgFeat.CodecSupportLimits.DataSize = sizeof(cfgSupport);
                cfgFeat.CodecSupportLimits.pH264Support = &cfgSupport;
                if (FAILED(videoDevice->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT, &cfgFeat, sizeof(cfgFeat))) || !cfgFeat.IsSupported)
                    continue;

                D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC_PICTURE_CONTROL_SUPPORT picFeat{};
                picFeat.Codec = D3D12_VIDEO_ENCODER_CODEC_H264;
                picFeat.Profile.DataSize = sizeof(candidate);
                picFeat.Profile.pH264Profile = &candidate;
                picFeat.PictureSupport.DataSize = sizeof(picSupport);
                picFeat.PictureSupport.pH264Support = &picSupport;
                if (FAILED(videoDevice->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_CODEC_PICTURE_CONTROL_SUPPORT, &picFeat, sizeof(picFeat))) || !picFeat.IsSupported)
                    continue;

                if (picSupport.MaxDPBCapacity < 2 || picSupport.MaxL0ReferencesForP < 1)
                    continue;

                caps.profile = candidate;
                caps.maxDpbCapacity = picSupport.MaxDPBCapacity;
                foundProfile = true;
                break;
            }

            if (!foundProfile)
            {
                errorOut = L"No supported D3D12 H.264 High/Main NV12 profile found";
                return E_NOTIMPL;
            }

            caps.codecConfig = {};
            if ((cfgSupport.SupportFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_H264_FLAG_CABAC_ENCODING_SUPPORT) != 0)
                caps.codecConfig.ConfigurationFlags |= D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_ENABLE_CABAC_ENCODING;
            if (caps.profile == D3D12_VIDEO_ENCODER_PROFILE_H264_HIGH &&
                (cfgSupport.SupportFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT_H264_FLAG_ADAPTIVE_8x8_TRANSFORM_ENCODING_SUPPORT) != 0)
            {
                caps.codecConfig.ConfigurationFlags |= D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_USE_ADAPTIVE_8x8_TRANSFORM;
            }
            caps.codecConfig.DirectModeConfig = D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_DIRECT_MODES_DISABLED;
            caps.codecConfig.DisableDeblockingFilterConfig =
                D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_SLICES_DEBLOCKING_MODE_0_ALL_LUMA_CHROMA_SLICE_BLOCK_EDGES_ALWAYS_FILTERED;

            caps.gop = {};
            caps.gop.GOPLength = std::clamp<uint32_t>(gopLength > 0 ? gopLength : 120u, 1u, 120u);
            caps.gop.PPicturePeriod = 1;
            caps.gop.pic_order_cnt_type = 0;
            caps.gop.log2_max_frame_num_minus4 = 4;
            caps.gop.log2_max_pic_order_cnt_lsb_minus4 = 4;

            const uint64_t avgBitrate = targetBitrate > 0 ? targetBitrate : 12000000ull;
            const uint64_t maxBitrate = peakBitrate >= avgBitrate ? peakBitrate : (avgBitrate * 3ull / 2ull);
            const uint32_t safeQp = std::clamp<uint32_t>(qp > 0 ? qp : 20u, 10u, 45u);

            caps.vbr = {};
            caps.vbr.TargetAvgBitRate = avgBitrate;
            caps.vbr.PeakBitRate = maxBitrate;

            caps.cbr = {};
            caps.cbr.TargetBitRate = avgBitrate;

            caps.cqp = {};
            caps.cqp.ConstantQP_FullIntracodedFrame = safeQp;
            caps.cqp.ConstantQP_InterPredictedFrame_PrevRefOnly = std::min<uint32_t>(safeQp + 2u, 51u);
            caps.cqp.ConstantQP_InterPredictedFrame_BiDirectionalRef = std::min<uint32_t>(safeQp + 4u, 51u);

            const D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE rcCandidates[] = {
                D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR,
                D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR,
                D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CQP
            };

            const D3D12_VIDEO_ENCODER_PICTURE_RESOLUTION_DESC resDesc{ width, height };
            bool supportOk = false;

            for (auto rcMode : rcCandidates)
            {
                D3D12_FEATURE_DATA_VIDEO_ENCODER_RATE_CONTROL_MODE rcFeat{};
                rcFeat.Codec = D3D12_VIDEO_ENCODER_CODEC_H264;
                rcFeat.RateControlMode = rcMode;
                if (FAILED(videoDevice->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_RATE_CONTROL_MODE, &rcFeat, sizeof(rcFeat))) || !rcFeat.IsSupported)
                    continue;

                D3D12_VIDEO_ENCODER_PROFILE_H264 suggestedProfile = caps.profile;
                D3D12_VIDEO_ENCODER_LEVELS_H264 suggestedLevel = D3D12_VIDEO_ENCODER_LEVELS_H264_42;
                D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOLUTION_SUPPORT_LIMITS resLimits{};

                D3D12_FEATURE_DATA_VIDEO_ENCODER_SUPPORT support{};
                support.Codec = D3D12_VIDEO_ENCODER_CODEC_H264;
                support.InputFormat = DXGI_FORMAT_NV12;
                support.CodecConfiguration.DataSize = sizeof(caps.codecConfig);
                support.CodecConfiguration.pH264Config = &caps.codecConfig;
                support.CodecGopSequence.DataSize = sizeof(caps.gop);
                support.CodecGopSequence.pH264GroupOfPictures = &caps.gop;
                support.RateControl.Mode = rcMode;
                support.RateControl.Flags = D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_NONE;
                support.RateControl.TargetFrameRate = { fpsNum, fpsDen };
                if (rcMode == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR)
                {
                    support.RateControl.ConfigParams.DataSize = sizeof(caps.vbr);
                    support.RateControl.ConfigParams.pConfiguration_VBR = &caps.vbr;
                }
                else if (rcMode == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR)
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
                support.pResolutionList = &resDesc;
                support.MaxReferenceFramesInDPB = D3D12H264Encoder::kDpbCount;
                support.SuggestedProfile.DataSize = sizeof(suggestedProfile);
                support.SuggestedProfile.pH264Profile = &suggestedProfile;
                support.SuggestedLevel.DataSize = sizeof(suggestedLevel);
                support.SuggestedLevel.pH264LevelSetting = &suggestedLevel;
                support.pResolutionDependentSupport = &resLimits;

                hr = videoDevice->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_SUPPORT, &support, sizeof(support));
                caps.validationFlags = support.ValidationFlags;
                caps.supportFlags = support.SupportFlags;

                if (SUCCEEDED(hr) &&
                    (support.SupportFlags & D3D12_VIDEO_ENCODER_SUPPORT_FLAG_GENERAL_SUPPORT_OK) != 0 &&
                    support.ValidationFlags == D3D12_VIDEO_ENCODER_VALIDATION_FLAG_NONE)
                {
                    caps.rateControlMode = rcMode;
                    caps.rateControlFlags = D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_NONE;
                    caps.useRateControlExt1 = false;
                    caps.profile = suggestedProfile;
                    caps.level = suggestedLevel;
                    caps.maxSubregions = std::max<uint32_t>(1u, resLimits.MaxSubregionsNumber);

                    const auto needFlags =
                        D3D12_VIDEO_ENCODER_SUPPORT_FLAG_RATE_CONTROL_EXTENSION1_SUPPORT |
                        D3D12_VIDEO_ENCODER_SUPPORT_FLAG_RATE_CONTROL_QUALITY_VS_SPEED_AVAILABLE;
                    if ((support.SupportFlags & needFlags) == needFlags)
                    {
                        caps.vbr1 = {};
                        caps.vbr1.TargetAvgBitRate = caps.vbr.TargetAvgBitRate;
                        caps.vbr1.PeakBitRate = caps.vbr.PeakBitRate;
                        caps.vbr1.QualityVsSpeed = 0;

                        caps.cbr1 = {};
                        caps.cbr1.TargetBitRate = caps.cbr.TargetBitRate;
                        caps.cbr1.QualityVsSpeed = 0;

                        caps.cqp1 = {};
                        caps.cqp1.ConstantQP_FullIntracodedFrame = caps.cqp.ConstantQP_FullIntracodedFrame;
                        caps.cqp1.ConstantQP_InterPredictedFrame_PrevRefOnly = caps.cqp.ConstantQP_InterPredictedFrame_PrevRefOnly;
                        caps.cqp1.ConstantQP_InterPredictedFrame_BiDirectionalRef = caps.cqp.ConstantQP_InterPredictedFrame_BiDirectionalRef;
                        caps.cqp1.QualityVsSpeed = 0;

                        D3D12_VIDEO_ENCODER_PROFILE_H264 s1Profile = caps.profile;
                        D3D12_VIDEO_ENCODER_LEVELS_H264 s1Level = caps.level;
                        D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOLUTION_SUPPORT_LIMITS s1Limits{};
                        D3D12_FEATURE_DATA_VIDEO_ENCODER_SUPPORT1 support1{};
                        support1.Codec = D3D12_VIDEO_ENCODER_CODEC_H264;
                        support1.InputFormat = DXGI_FORMAT_NV12;
                        support1.CodecConfiguration = support.CodecConfiguration;
                        support1.CodecGopSequence = support.CodecGopSequence;
                        support1.RateControl.Mode = rcMode;
                        support1.RateControl.Flags =
                            D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_ENABLE_EXTENSION1_SUPPORT |
                            D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_ENABLE_QUALITY_VS_SPEED;
                        support1.RateControl.TargetFrameRate = { fpsNum, fpsDen };
                        if (rcMode == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR)
                        {
                            support1.RateControl.ConfigParams.DataSize = sizeof(caps.vbr1);
                            support1.RateControl.ConfigParams.pConfiguration_VBR1 = &caps.vbr1;
                        }
                        else if (rcMode == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR)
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
                        support1.pResolutionList = &resDesc;
                        support1.MaxReferenceFramesInDPB = D3D12H264Encoder::kDpbCount;
                        support1.SuggestedProfile.DataSize = sizeof(s1Profile);
                        support1.SuggestedProfile.pH264Profile = &s1Profile;
                        support1.SuggestedLevel.DataSize = sizeof(s1Level);
                        support1.SuggestedLevel.pH264LevelSetting = &s1Level;
                        support1.pResolutionDependentSupport = &s1Limits;

                        if (SUCCEEDED(videoDevice->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_SUPPORT1, &support1, sizeof(support1))) &&
                            (support1.SupportFlags & D3D12_VIDEO_ENCODER_SUPPORT_FLAG_GENERAL_SUPPORT_OK) != 0 &&
                            support1.ValidationFlags == D3D12_VIDEO_ENCODER_VALIDATION_FLAG_NONE)
                        {
                            caps.rateControlFlags = support1.RateControl.Flags;
                            caps.useRateControlExt1 = true;
                            caps.profile = s1Profile;
                            caps.level = s1Level;
                            caps.maxSubregions = std::max<uint32_t>(1u, s1Limits.MaxSubregionsNumber);
                        }
                    }

                    supportOk = true;
                    break;
                }
            }

            if (!supportOk)
            {
                wchar_t buf[256];
                swprintf_s(
                    buf,
                    L"D3D12 H.264 encoder config rejected (validation=0x%08X support=0x%08X)",
                    static_cast<unsigned int>(caps.validationFlags),
                    static_cast<unsigned int>(caps.supportFlags));
                errorOut = buf;
                return E_NOTIMPL;
            }

            D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOURCE_REQUIREMENTS req{};
            req.Codec = D3D12_VIDEO_ENCODER_CODEC_H264;
            req.Profile.DataSize = sizeof(caps.profile);
            req.Profile.pH264Profile = &caps.profile;
            req.InputFormat = DXGI_FORMAT_NV12;
            req.PictureTargetResolution = resDesc;
            hr = videoDevice->CheckFeatureSupport(D3D12_FEATURE_VIDEO_ENCODER_RESOURCE_REQUIREMENTS, &req, sizeof(req));
            if (FAILED(hr) || !req.IsSupported)
            {
                errorOut = FormatHr(L"CheckFeatureSupport(RESOURCE_REQUIREMENTS)", FAILED(hr) ? hr : E_NOTIMPL);
                return FAILED(hr) ? hr : E_NOTIMPL;
            }

            caps.bitstreamAlignment = std::max<uint32_t>(1u, req.CompressedBitstreamBufferAccessAlignment);
            caps.metadataAlignment = std::max<uint32_t>(1u, req.EncoderMetadataBufferAccessAlignment);
            caps.maxMetadataSize = std::max<uint32_t>(4096u, req.MaxEncoderOutputMetadataBufferSize);

            const DXGI_COLOR_SPACE_TYPE csCandidates[] = {
                DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709
            };

            bool vpSupported = false;
            for (auto outCs : csCandidates)
            {
                D3D12_FEATURE_DATA_VIDEO_PROCESS_SUPPORT vpFeat{};
                vpFeat.InputSample.Width = width;
                vpFeat.InputSample.Height = height;
                vpFeat.InputSample.Format.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                vpFeat.InputSample.Format.ColorSpace = DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
                vpFeat.InputFieldType = D3D12_VIDEO_FIELD_TYPE_NONE;
                vpFeat.InputStereoFormat = D3D12_VIDEO_FRAME_STEREO_FORMAT_NONE;
                vpFeat.InputFrameRate = { fpsNum, fpsDen };
                vpFeat.OutputFormat.Format = DXGI_FORMAT_NV12;
                vpFeat.OutputFormat.ColorSpace = outCs;
                vpFeat.OutputStereoFormat = D3D12_VIDEO_FRAME_STEREO_FORMAT_NONE;
                vpFeat.OutputFrameRate = { fpsNum, fpsDen };

                if (SUCCEEDED(videoDevice->CheckFeatureSupport(D3D12_FEATURE_VIDEO_PROCESS_SUPPORT, &vpFeat, sizeof(vpFeat))) &&
                    (vpFeat.SupportFlags & D3D12_VIDEO_PROCESS_SUPPORT_FLAG_SUPPORTED) != 0)
                {
                    caps.nv12ColorSpace = outCs;
                    vpSupported = true;
                    break;
                }
            }

            if (!vpSupported)
            {
                errorOut = L"D3D12 VideoProcessor BGRA8->NV12 BT.709 conversion is not supported";
                return E_NOTIMPL;
            }

            return S_OK;
        }
    }

    HRESULT ProbeD3D12H264Support(
        ID3D11Device* d3d11Device,
        uint32_t width,
        uint32_t height,
        uint32_t fpsNum,
        uint32_t fpsDen,
        FveProbeResult& result,
        std::wstring& errorOut)
    {
        result = {};
        if (width == 0 || height == 0 || (width & 1u) != 0 || (height & 1u) != 0)
        {
            errorOut = L"Width and height must be positive even numbers";
            result.hresult = E_INVALIDARG;
            return E_INVALIDARG;
        }

        Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
        Microsoft::WRL::ComPtr<ID3D12Device> device;
        Microsoft::WRL::ComPtr<ID3D12VideoDevice3> videoDevice;
        LUID luid{};
        std::wstring adapterName;
        HRESULT hr = ResolveAdapterAndCreateD3D12(d3d11Device, adapter, device, videoDevice, luid, adapterName, errorOut);
        if (FAILED(hr))
        {
            result.hresult = hr;
            return hr;
        }

        wcsncpy_s(result.adapterName, adapterName.c_str(), _TRUNCATE);

        const uint32_t safeFpsNum = fpsNum > 0 ? fpsNum : 60u;
        const uint32_t safeFpsDen = fpsDen > 0 ? fpsDen : 1u;
        const uint32_t gopLength = std::clamp<uint32_t>((safeFpsNum / safeFpsDen) * 2u, 30u, 120u);

        NegotiatedEncoderCaps caps{};
        hr = NegotiateCapabilities(videoDevice.Get(), width, height, safeFpsNum, safeFpsDen, gopLength, 12000000ull, 18000000ull, 20u, caps, errorOut);
        result.hresult = hr;
        result.validationFlags = static_cast<uint32_t>(caps.validationFlags);
        result.supportFlags = static_cast<uint32_t>(caps.supportFlags);
        result.maxDpbCapacity = caps.maxDpbCapacity;
        result.supported = SUCCEEDED(hr) ? 1 : 0;
        return hr;
    }

    D3D12H264Encoder::~D3D12H264Encoder()
    {
        Cleanup();
    }

    HRESULT D3D12H264Encoder::Initialize(const FveEncoderConfig& config, std::wstring& errorOut)
    {
        if (!config.outputPath || config.outputPath[0] == L'\0')
        {
            errorOut = L"Output path is required";
            return E_INVALIDARG;
        }

        std::vector<uint8_t> spsPps;
        uint32_t profileIdc = 100;
        uint32_t levelIdc = 42;
        HRESULT hr = InitializeCore(config, spsPps, profileIdc, levelIdc, errorOut);
        if (FAILED(hr))
            return hr;

        MfMuxerConfig muxConfig{};
        muxConfig.outputPath = config.outputPath;
        muxConfig.width = width_;
        muxConfig.height = height_;
        muxConfig.fpsNum = fpsNum_;
        muxConfig.fpsDen = fpsDen_;
        muxConfig.videoBitrate = rateControlMode_ == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR ? cbrConfig_.TargetBitRate : vbrConfig_.TargetAvgBitRate;
        muxConfig.profileIdc = profileIdc;
        muxConfig.levelIdc = levelIdc;
        muxConfig.audioSampleRate = config.audioSampleRate;
        muxConfig.audioChannels = config.audioChannels;
        muxConfig.audioBitrate = config.audioBitrate;
        muxConfig.spsPpsAnnexB = std::move(spsPps);

        return muxer_.Initialize(muxConfig, errorOut);
    }

    HRESULT D3D12H264Encoder::InitializePacketMode(
        const FveEncoderConfig& config,
        FvePacketCallback callback,
        void* userData,
        std::vector<uint8_t>& outSpsPps,
        uint32_t& outProfileIdc,
        uint32_t& outLevelIdc,
        std::wstring& errorOut)
    {
        if (!callback)
        {
            errorOut = L"Packet callback is required";
            return E_INVALIDARG;
        }

        packetCallback_ = callback;
        packetUserData_ = userData;
        return InitializeCore(config, outSpsPps, outProfileIdc, outLevelIdc, errorOut);
    }

    HRESULT D3D12H264Encoder::InitializeCore(
        const FveEncoderConfig& config,
        std::vector<uint8_t>& outSpsPps,
        uint32_t& outProfileIdc,
        uint32_t& outLevelIdc,
        std::wstring& errorOut)
    {
        if (config.width == 0 || config.height == 0 || (config.width & 1u) != 0 || (config.height & 1u) != 0)
        {
            errorOut = L"Width and height must be positive even numbers";
            return E_INVALIDARG;
        }

        width_ = config.width;
        height_ = config.height;
        fpsNum_ = config.fpsNum > 0 ? config.fpsNum : 60u;
        fpsDen_ = config.fpsDen > 0 ? config.fpsDen : 1u;
        gopLength_ = std::clamp<uint32_t>(config.gopLength > 0 ? config.gopLength : (fpsNum_ / fpsDen_) * 2u, 1u, 120u);

        Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
        std::wstring adapterName;
        auto* initD3D11 = static_cast<ID3D11Device*>(config.d3d11Device);
        HRESULT hr = ResolveAdapterAndCreateD3D12(initD3D11, adapter, device_, videoDevice_, adapterLuid_, adapterName, errorOut);
        if (FAILED(hr))
            return hr;

        NegotiatedEncoderCaps caps{};
        hr = NegotiateCapabilities(
            videoDevice_.Get(),
            width_,
            height_,
            fpsNum_,
            fpsDen_,
            gopLength_,
            config.targetBitrate,
            config.peakBitrate,
            config.qp,
            caps,
            errorOut);
        if (FAILED(hr))
            return hr;

        h264Profile_ = caps.profile;
        h264Level_ = caps.level;
        h264Config_ = caps.codecConfig;
        h264Gop_ = caps.gop;
        rateControlMode_ = caps.rateControlMode;
        rateControlFlags_ = caps.rateControlFlags;
        useRateControlExt1_ = caps.useRateControlExt1;
        vbrConfig_ = caps.vbr;
        cbrConfig_ = caps.cbr;
        cqpConfig_ = caps.cqp;
        vbr1Config_ = caps.vbr1;
        cbr1Config_ = caps.cbr1;
        cqp1Config_ = caps.cqp1;
        nv12ColorSpace_ = caps.nv12ColorSpace;
        maxSubregions_ = caps.maxSubregions;
        requireTextureArrays_ = (caps.supportFlags & D3D12_VIDEO_ENCODER_SUPPORT_FLAG_RECONSTRUCTED_FRAMES_REQUIRE_TEXTURE_ARRAYS) != 0;

        D3D12_COMMAND_QUEUE_DESC vpQueueDesc{};
        vpQueueDesc.Type = D3D12_COMMAND_LIST_TYPE_VIDEO_PROCESS;
        hr = device_->CreateCommandQueue(&vpQueueDesc, IID_PPV_ARGS(&vpQueue_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateCommandQueue(VIDEO_PROCESS)", hr);
            return hr;
        }

        D3D12_COMMAND_QUEUE_DESC encQueueDesc{};
        encQueueDesc.Type = D3D12_COMMAND_LIST_TYPE_VIDEO_ENCODE;
        hr = device_->CreateCommandQueue(&encQueueDesc, IID_PPV_ARGS(&encQueue_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateCommandQueue(VIDEO_ENCODE)", hr);
            return hr;
        }

        D3D12_COMMAND_QUEUE_DESC copyQueueDesc{};
        copyQueueDesc.Type = D3D12_COMMAND_LIST_TYPE_COPY;
        hr = device_->CreateCommandQueue(&copyQueueDesc, IID_PPV_ARGS(&copyQueue_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateCommandQueue(COPY)", hr);
            return hr;
        }

        hr = device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&vpFence_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateFence(vp)", hr);
            return hr;
        }
        hr = device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&encFence_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateFence(enc)", hr);
            return hr;
        }
        hr = device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&copyFence_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateFence(copy)", hr);
            return hr;
        }

        vpEvent_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        encEvent_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        copyEvent_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!vpEvent_ || !encEvent_ || !copyEvent_)
        {
            errorOut = L"CreateEventW failed";
            return HRESULT_FROM_WIN32(GetLastError());
        }

        D3D12_VIDEO_PROCESS_INPUT_STREAM_DESC vpIn{};
        vpIn.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        vpIn.ColorSpace = DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
        vpIn.SourceAspectRatio = { 1, 1 };
        vpIn.DestinationAspectRatio = { 1, 1 };
        vpIn.FrameRate = { fpsNum_, fpsDen_ };
        vpIn.SourceSizeRange = { width_, height_, width_, height_ };
        vpIn.DestinationSizeRange = { width_, height_, width_, height_ };
        vpIn.FieldType = D3D12_VIDEO_FIELD_TYPE_NONE;
        vpIn.StereoFormat = D3D12_VIDEO_FRAME_STEREO_FORMAT_NONE;

        D3D12_VIDEO_PROCESS_OUTPUT_STREAM_DESC vpOut{};
        vpOut.Format = DXGI_FORMAT_NV12;
        vpOut.ColorSpace = nv12ColorSpace_;
        vpOut.AlphaFillMode = D3D12_VIDEO_PROCESS_ALPHA_FILL_MODE_OPAQUE;
        vpOut.FrameRate = { fpsNum_, fpsDen_ };
        vpOut.EnableStereo = FALSE;

        hr = videoDevice_->CreateVideoProcessor(0, &vpOut, 1, &vpIn, IID_PPV_ARGS(&videoProcessor_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateVideoProcessor", hr);
            return hr;
        }

        D3D12_VIDEO_ENCODER_DESC encDesc{};
        encDesc.NodeMask = 0;
        encDesc.Flags = D3D12_VIDEO_ENCODER_FLAG_NONE;
        encDesc.EncodeCodec = D3D12_VIDEO_ENCODER_CODEC_H264;
        encDesc.EncodeProfile.DataSize = sizeof(h264Profile_);
        encDesc.EncodeProfile.pH264Profile = &h264Profile_;
        encDesc.InputFormat = DXGI_FORMAT_NV12;
        encDesc.CodecConfiguration.DataSize = sizeof(h264Config_);
        encDesc.CodecConfiguration.pH264Config = &h264Config_;
        encDesc.MaxMotionEstimationPrecision = D3D12_VIDEO_ENCODER_MOTION_ESTIMATION_PRECISION_MODE_MAXIMUM;

        hr = videoDevice_->CreateVideoEncoder(&encDesc, IID_PPV_ARGS(&videoEncoder_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateVideoEncoder", hr);
            return hr;
        }

        const D3D12_VIDEO_ENCODER_PICTURE_RESOLUTION_DESC resDesc{ width_, height_ };
        D3D12_VIDEO_ENCODER_HEAP_DESC heapDesc{};
        heapDesc.NodeMask = 0;
        heapDesc.Flags = D3D12_VIDEO_ENCODER_HEAP_FLAG_NONE;
        heapDesc.EncodeCodec = D3D12_VIDEO_ENCODER_CODEC_H264;
        heapDesc.EncodeProfile.DataSize = sizeof(h264Profile_);
        heapDesc.EncodeProfile.pH264Profile = &h264Profile_;
        heapDesc.EncodeLevel.DataSize = sizeof(h264Level_);
        heapDesc.EncodeLevel.pH264LevelSetting = &h264Level_;
        heapDesc.ResolutionsListCount = 1;
        heapDesc.pResolutionList = &resDesc;

        hr = videoDevice_->CreateVideoEncoderHeap(&heapDesc, IID_PPV_ARGS(&videoEncoderHeap_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateVideoEncoderHeap", hr);
            return hr;
        }

        const auto defaultHeap = MakeHeapProps(D3D12_HEAP_TYPE_DEFAULT);
        const auto readbackHeap = MakeHeapProps(D3D12_HEAP_TYPE_READBACK);

        const auto dpbFlags = D3D12_RESOURCE_FLAG_VIDEO_ENCODE_REFERENCE_ONLY | D3D12_RESOURCE_FLAG_DENY_SHADER_RESOURCE;
        if (requireTextureArrays_)
        {
            const auto dpbDesc = MakeTexture2DDesc(DXGI_FORMAT_NV12, width_, height_, static_cast<uint16_t>(kDpbCount), dpbFlags);
            hr = device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &dpbDesc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&dpbArray_));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateCommittedResource(dpbArray)", hr);
                return hr;
            }
        }
        else
        {
            const auto dpbDesc = MakeTexture2DDesc(DXGI_FORMAT_NV12, width_, height_, 1, dpbFlags);
            for (uint32_t i = 0; i < kDpbCount; ++i)
            {
                hr = device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &dpbDesc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&dpbTextures_[i]));
                if (FAILED(hr))
                {
                    errorOut = FormatHr(L"CreateCommittedResource(dpbTexture)", hr);
                    return hr;
                }
            }
        }

        const uint64_t minBitstream = std::max<uint64_t>(4ull * 1024ull * 1024ull, static_cast<uint64_t>(width_) * height_ * 2ull);
        bitstreamBufferSize_ = AlignUp(minBitstream, std::max<uint64_t>(caps.bitstreamAlignment, 65536ull));
        rawMetadataBufferSize_ = AlignUp(caps.maxMetadataSize, std::max<uint64_t>(caps.metadataAlignment, 4096ull));
        const uint64_t resolvedNeed = sizeof(D3D12_VIDEO_ENCODER_OUTPUT_METADATA) +
            static_cast<uint64_t>(maxSubregions_) * sizeof(D3D12_VIDEO_ENCODER_FRAME_SUBREGION_METADATA);
        resolvedMetadataBufferSize_ = AlignUp(resolvedNeed, 4096ull);

        const auto nv12Desc = MakeTexture2DDesc(DXGI_FORMAT_NV12, width_, height_, 1, D3D12_RESOURCE_FLAG_NONE);
        const auto bsDesc = MakeBufferDesc(bitstreamBufferSize_);
        const auto rawMetaDesc = MakeBufferDesc(rawMetadataBufferSize_);
        const auto resolvedMetaDesc = MakeBufferDesc(resolvedMetadataBufferSize_);

        for (uint32_t i = 0; i < kSlotCount; ++i)
        {
            auto& slot = slots_[i];
            hr = device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_VIDEO_PROCESS, IID_PPV_ARGS(&slot.vpAllocator));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateCommandAllocator(vp)", hr);
                return hr;
            }
            hr = device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_VIDEO_ENCODE, IID_PPV_ARGS(&slot.encAllocator));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateCommandAllocator(enc)", hr);
                return hr;
            }
            hr = device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COPY, IID_PPV_ARGS(&slot.copyAllocator));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateCommandAllocator(copy)", hr);
                return hr;
            }

            hr = device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &nv12Desc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&slot.nv12Input));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateCommittedResource(nv12Input)", hr);
                return hr;
            }
            hr = device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &bsDesc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&slot.compressedBitstream));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateCommittedResource(bitstream)", hr);
                return hr;
            }
            hr = device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &rawMetaDesc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&slot.rawMetadata));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateCommittedResource(rawMetadata)", hr);
                return hr;
            }
            hr = device_->CreateCommittedResource(&readbackHeap, D3D12_HEAP_FLAG_NONE, &resolvedMetaDesc, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&slot.resolvedMetadata));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateCommittedResource(resolvedMetadata)", hr);
                return hr;
            }
            hr = device_->CreateCommittedResource(&readbackHeap, D3D12_HEAP_FLAG_NONE, &bsDesc, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&slot.bitstreamReadback));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateCommittedResource(bitstreamReadback)", hr);
                return hr;
            }
        }

        hr = device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_VIDEO_PROCESS, slots_[0].vpAllocator.Get(), nullptr, IID_PPV_ARGS(&vpCmdList_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateCommandList(vp)", hr);
            return hr;
        }
        vpCmdList_->Close();

        hr = device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_VIDEO_ENCODE, slots_[0].encAllocator.Get(), nullptr, IID_PPV_ARGS(&encCmdList_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateCommandList(enc)", hr);
            return hr;
        }
        encCmdList_->Close();

        hr = device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COPY, slots_[0].copyAllocator.Get(), nullptr, IID_PPV_ARGS(&copyCmdList_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"CreateCommandList(copy)", hr);
            return hr;
        }
        copyCmdList_->Close();

        if (initD3D11)
        {
            hr = EnsureD3D11Interop(initD3D11, errorOut);
            if (FAILED(hr))
                return hr;
        }

        H264HeaderParams headerParams{};
        headerParams.width = width_;
        headerParams.height = height_;
        headerParams.fpsNum = fpsNum_;
        headerParams.fpsDen = fpsDen_;
        headerParams.profileIdc = ProfileEnumToIdc(h264Profile_);
        headerParams.levelIdc = LevelEnumToIdc(h264Level_);
        headerParams.cabac = (h264Config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_ENABLE_CABAC_ENCODING) != 0;
        headerParams.transform8x8 = (h264Config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_USE_ADAPTIVE_8x8_TRANSFORM) != 0;
        headerParams.constrainedIntraPred = (h264Config_.ConfigurationFlags & D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION_H264_FLAG_USE_CONSTRAINED_INTRAPREDICTION) != 0;
        headerParams.log2MaxFrameNumMinus4 = h264Gop_.log2_max_frame_num_minus4;
        headerParams.log2MaxPicOrderCntLsbMinus4 = h264Gop_.log2_max_pic_order_cnt_lsb_minus4;
        headerParams.maxNumRefFrames = 1;

        outProfileIdc = headerParams.profileIdc;
        outLevelIdc = headerParams.levelIdc;
        outSpsPps = BuildH264SpsPpsAnnexB(headerParams);
        return S_OK;
    }

    HRESULT D3D12H264Encoder::BeginChunk(uint64_t startFrameIndex, uint32_t idrPicId, std::wstring& errorOut)
    {
        if (finalized_)
            return E_UNEXPECTED;

        HRESULT hr = FlushChunk(errorOut);
        if (FAILED(hr))
            return hr;

        currentFrameIndex_ = startFrameIndex;
        frameInGop_ = 0;
        idrPicId_ = idrPicId & 1u;
        forceNextIdr_ = true;
        lastValidNv12Slot_ = -1;
        return S_OK;
    }

    HRESULT D3D12H264Encoder::FlushChunk(std::wstring& errorOut)
    {
        HRESULT firstHr = S_OK;
        while (!encodeOrder_.empty())
        {
            HRESULT hr = FlushNextEncode(errorOut);
            if (FAILED(hr) && SUCCEEDED(firstHr))
                firstHr = hr;
        }
        while (!copyOrder_.empty())
        {
            HRESULT hr = FlushNextCopy(errorOut);
            if (FAILED(hr) && SUCCEEDED(firstHr))
                firstHr = hr;
        }
        return firstHr;
    }

    HRESULT D3D12H264Encoder::EnsureD3D11Interop(ID3D11Device* device, std::wstring& errorOut)
    {
        if (!device)
        {
            if (d3d11Device_)
                return S_OK;

            Microsoft::WRL::ComPtr<IDXGIFactory4> factory;
            HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"CreateDXGIFactory1(interop)", hr);
                return hr;
            }
            Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
            hr = factory->EnumAdapterByLuid(adapterLuid_, IID_PPV_ARGS(&adapter));
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"EnumAdapterByLuid(interop)", hr);
                return hr;
            }

            D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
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
                errorOut = FormatHr(L"D3D11CreateDevice(interop)", hr);
                return hr;
            }
            return EnsureD3D11Interop(created.Get(), errorOut);
        }

        if (d3d11Device_.Get() == device)
            return S_OK;

        if (d3d11Device_)
        {
            errorOut = L"D3D11 device changed during active encoding session";
            return E_INVALIDARG;
        }

        Microsoft::WRL::ComPtr<IDXGIDevice> dxgiDev;
        HRESULT hr = device->QueryInterface(IID_PPV_ARGS(&dxgiDev));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"QueryInterface(IDXGIDevice)", hr);
            return hr;
        }
        Microsoft::WRL::ComPtr<IDXGIAdapter> dxgiAdapter;
        hr = dxgiDev->GetAdapter(&dxgiAdapter);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"IDXGIDevice::GetAdapter", hr);
            return hr;
        }
        DXGI_ADAPTER_DESC adDesc{};
        hr = dxgiAdapter->GetDesc(&adDesc);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"IDXGIAdapter::GetDesc", hr);
            return hr;
        }
        if (adDesc.AdapterLuid.HighPart != adapterLuid_.HighPart || adDesc.AdapterLuid.LowPart != adapterLuid_.LowPart)
        {
            errorOut = L"D3D11 texture adapter LUID does not match D3D12 device adapter";
            return E_INVALIDARG;
        }

        d3d11Device_ = device;
        hr = d3d11Device_.As(&d3d11Device5_);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"QueryInterface(ID3D11Device5)", hr);
            return hr;
        }

        Microsoft::WRL::ComPtr<ID3D11DeviceContext> ctx;
        d3d11Device_->GetImmediateContext(&ctx);
        hr = ctx.As(&d3d11Context4_);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"QueryInterface(ID3D11DeviceContext4)", hr);
            return hr;
        }

        hr = d3d11Device5_->CreateFence(0, D3D11_FENCE_FLAG_SHARED, IID_PPV_ARGS(&d3d11Fence_));
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"ID3D11Device5::CreateFence", hr);
            return hr;
        }

        HANDLE fenceHandle = nullptr;
        hr = d3d11Fence_->CreateSharedHandle(nullptr, GENERIC_ALL, nullptr, &fenceHandle);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"ID3D11Fence::CreateSharedHandle", hr);
            return hr;
        }

        hr = device_->OpenSharedHandle(fenceHandle, IID_PPV_ARGS(&d3d12SharedFence_));
        CloseHandle(fenceHandle);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"ID3D12Device::OpenSharedHandle(fence)", hr);
            return hr;
        }

        D3D11_TEXTURE2D_DESC texDesc{};
        texDesc.Width = width_;
        texDesc.Height = height_;
        texDesc.MipLevels = 1;
        texDesc.ArraySize = 1;
        texDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        texDesc.SampleDesc = { 1, 0 };
        texDesc.Usage = D3D11_USAGE_DEFAULT;
        texDesc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        texDesc.CPUAccessFlags = 0;
        texDesc.MiscFlags = D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_NTHANDLE;

        for (uint32_t i = 0; i < kSlotCount; ++i)
        {
            hr = d3d11Device_->CreateTexture2D(&texDesc, nullptr, &slots_[i].sharedBgraD3D11);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"ID3D11Device::CreateTexture2D(shared)", hr);
                return hr;
            }

            Microsoft::WRL::ComPtr<IDXGIResource1> res1;
            hr = slots_[i].sharedBgraD3D11.As(&res1);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"QueryInterface(IDXGIResource1)", hr);
                return hr;
            }

            HANDLE texHandle = nullptr;
            hr = res1->CreateSharedHandle(nullptr, GENERIC_ALL, nullptr, &texHandle);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"IDXGIResource1::CreateSharedHandle", hr);
                return hr;
            }

            hr = device_->OpenSharedHandle(texHandle, IID_PPV_ARGS(&slots_[i].sharedBgraD3D12));
            CloseHandle(texHandle);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"ID3D12Device::OpenSharedHandle(texture)", hr);
                return hr;
            }
        }

        return S_OK;
    }

    HRESULT D3D12H264Encoder::EncodeD3D11Texture(ID3D11Texture2D* texture, bool reusePreviousInput, std::wstring& errorOut)
    {
        if (finalized_)
            return E_UNEXPECTED;
        if (!texture && !(reusePreviousInput && lastValidNv12Slot_ >= 0))
            return E_INVALIDARG;

        const bool canReuse = reusePreviousInput && lastValidNv12Slot_ >= 0;
        if (!canReuse)
        {
            Microsoft::WRL::ComPtr<ID3D11Device> srcDev;
            texture->GetDevice(&srcDev);
            HRESULT hr = EnsureD3D11Interop(srcDev.Get(), errorOut);
            if (FAILED(hr))
                return hr;
        }

        const uint32_t slotIdx = nextSlot_ % kSlotCount;
        HRESULT hr = WaitForSlotAvailable(slotIdx, errorOut);
        if (FAILED(hr))
            return hr;

        uint32_t nv12Idx = slotIdx;
        if (canReuse)
        {
            nv12Idx = static_cast<uint32_t>(lastValidNv12Slot_);
        }
        else
        {
            if (nv12LastEncFence_[slotIdx] > 0)
            {
                hr = WaitFence(encFence_.Get(), encEvent_, nv12LastEncFence_[slotIdx], errorOut);
                if (FAILED(hr))
                    return hr;
            }
            if (slots_[slotIdx].vpFenceValue > 0)
            {
                hr = WaitFence(vpFence_.Get(), vpEvent_, slots_[slotIdx].vpFenceValue, errorOut);
                if (FAILED(hr))
                    return hr;
            }

            d3d11Context4_->CopyResource(slots_[slotIdx].sharedBgraD3D11.Get(), texture);
            ++sharedFenceValue_;
            hr = d3d11Context4_->Signal(d3d11Fence_.Get(), sharedFenceValue_);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"ID3D11DeviceContext4::Signal", hr);
                return hr;
            }
            d3d11Context4_->Flush();
            lastValidNv12Slot_ = static_cast<int32_t>(slotIdx);
        }

        hr = SubmitFrame(slotIdx, nv12Idx, !canReuse, errorOut);
        if (FAILED(hr))
            return hr;

        ++nextSlot_;
        return PumpCompleted(errorOut);
    }

    HRESULT D3D12H264Encoder::EncodeBgraBuffer(const uint8_t* bgraData, uint32_t stride, bool reusePreviousInput, std::wstring& errorOut)
    {
        if (finalized_)
            return E_UNEXPECTED;
        if (!bgraData && !(reusePreviousInput && lastValidNv12Slot_ >= 0))
            return E_INVALIDARG;

        const bool canReuse = reusePreviousInput && lastValidNv12Slot_ >= 0;
        if (!canReuse)
        {
            HRESULT hr = EnsureD3D11Interop(nullptr, errorOut);
            if (FAILED(hr))
                return hr;
        }

        const uint32_t slotIdx = nextSlot_ % kSlotCount;
        HRESULT hr = WaitForSlotAvailable(slotIdx, errorOut);
        if (FAILED(hr))
            return hr;

        uint32_t nv12Idx = slotIdx;
        if (canReuse)
        {
            nv12Idx = static_cast<uint32_t>(lastValidNv12Slot_);
        }
        else
        {
            if (nv12LastEncFence_[slotIdx] > 0)
            {
                hr = WaitFence(encFence_.Get(), encEvent_, nv12LastEncFence_[slotIdx], errorOut);
                if (FAILED(hr))
                    return hr;
            }
            if (slots_[slotIdx].vpFenceValue > 0)
            {
                hr = WaitFence(vpFence_.Get(), vpEvent_, slots_[slotIdx].vpFenceValue, errorOut);
                if (FAILED(hr))
                    return hr;
            }

            d3d11Context4_->UpdateSubresource(slots_[slotIdx].sharedBgraD3D11.Get(), 0, nullptr, bgraData, stride, 0);
            ++sharedFenceValue_;
            hr = d3d11Context4_->Signal(d3d11Fence_.Get(), sharedFenceValue_);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"ID3D11DeviceContext4::Signal(cpu)", hr);
                return hr;
            }
            d3d11Context4_->Flush();
            lastValidNv12Slot_ = static_cast<int32_t>(slotIdx);
        }

        hr = SubmitFrame(slotIdx, nv12Idx, !canReuse, errorOut);
        if (FAILED(hr))
            return hr;

        ++nextSlot_;
        return PumpCompleted(errorOut);
    }

    HRESULT D3D12H264Encoder::SubmitFrame(uint32_t slotIdx, uint32_t nv12Idx, bool runVideoProcess, std::wstring& errorOut)
    {
        auto& slot = slots_[slotIdx];
        HRESULT hr = S_OK;

        if (runVideoProcess)
        {
            hr = vpQueue_->Wait(d3d12SharedFence_.Get(), sharedFenceValue_);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"vpQueue::Wait(sharedFence)", hr);
                return hr;
            }

            hr = slot.vpAllocator->Reset();
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"vpAllocator::Reset", hr);
                return hr;
            }
            hr = vpCmdList_->Reset(slot.vpAllocator.Get());
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"vpCmdList::Reset", hr);
                return hr;
            }

            D3D12_RESOURCE_BARRIER preVp[2] = {
                MakeTransition(slot.sharedBgraD3D12.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_PROCESS_READ),
                MakeTransition(slot.nv12Input.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_PROCESS_WRITE)
            };
            vpCmdList_->ResourceBarrier(2, preVp);

            D3D12_VIDEO_PROCESS_INPUT_STREAM_ARGUMENTS vpInArgs{};
            vpInArgs.InputStream[0].pTexture2D = slot.sharedBgraD3D12.Get();
            vpInArgs.InputStream[0].Subresource = 0;
            vpInArgs.Transform.SourceRectangle = { 0, 0, static_cast<LONG>(width_), static_cast<LONG>(height_) };
            vpInArgs.Transform.DestinationRectangle = { 0, 0, static_cast<LONG>(width_), static_cast<LONG>(height_) };
            vpInArgs.Transform.Orientation = D3D12_VIDEO_PROCESS_ORIENTATION_DEFAULT;

            D3D12_VIDEO_PROCESS_OUTPUT_STREAM_ARGUMENTS vpOutArgs{};
            vpOutArgs.OutputStream[0].pTexture2D = slot.nv12Input.Get();
            vpOutArgs.OutputStream[0].Subresource = 0;
            vpOutArgs.TargetRectangle = { 0, 0, static_cast<LONG>(width_), static_cast<LONG>(height_) };

            vpCmdList_->ProcessFrames(videoProcessor_.Get(), &vpOutArgs, 1, &vpInArgs);

            D3D12_RESOURCE_BARRIER postVp[2] = {
                MakeTransition(slot.sharedBgraD3D12.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_PROCESS_READ, D3D12_RESOURCE_STATE_COMMON),
                MakeTransition(slot.nv12Input.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_PROCESS_WRITE, D3D12_RESOURCE_STATE_COMMON)
            };
            vpCmdList_->ResourceBarrier(2, postVp);

            hr = vpCmdList_->Close();
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"vpCmdList::Close", hr);
                return hr;
            }

            ID3D12CommandList* vpLists[] = { vpCmdList_.Get() };
            vpQueue_->ExecuteCommandLists(1, vpLists);
            ++vpFenceValue_;
            hr = vpQueue_->Signal(vpFence_.Get(), vpFenceValue_);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"vpQueue::Signal", hr);
                return hr;
            }
            slot.vpFenceValue = vpFenceValue_;

            hr = encQueue_->Wait(vpFence_.Get(), vpFenceValue_);
            if (FAILED(hr))
            {
                errorOut = FormatHr(L"encQueue::Wait(vpFence)", hr);
                return hr;
            }
        }

        hr = slot.encAllocator->Reset();
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"encAllocator::Reset", hr);
            return hr;
        }
        hr = encCmdList_->Reset(slot.encAllocator.Get());
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"encCmdList::Reset", hr);
            return hr;
        }

        const bool isIdr = forceNextIdr_ || (frameInGop_ >= h264Gop_.GOPLength);
        if (isIdr)
        {
            if (!forceNextIdr_)
                idrPicId_ = (idrPicId_ + 1u) & 1u;
            forceNextIdr_ = false;
            frameInGop_ = 0;
        }

        const uint32_t frameNum = frameInGop_;
        const uint32_t poc = frameInGop_ * 2u;
        const uint32_t reconDpbIdx = frameInGop_ & 1u;
        const uint32_t refDpbIdx = (frameInGop_ - 1u) & 1u;

        ID3D12Resource* nv12Tex = slots_[nv12Idx].nv12Input.Get();
        ID3D12Resource* reconTex = requireTextureArrays_ ? dpbArray_.Get() : dpbTextures_[reconDpbIdx].Get();
        const uint32_t reconSubres = requireTextureArrays_ ? reconDpbIdx : 0u;
        ID3D12Resource* refTex = requireTextureArrays_ ? dpbArray_.Get() : dpbTextures_[refDpbIdx].Get();
        uint32_t refSubres = requireTextureArrays_ ? refDpbIdx : 0u;

        std::vector<D3D12_RESOURCE_BARRIER> preEnc;
        preEnc.reserve(8);
        preEnc.push_back(MakeTransition(nv12Tex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ));
        preEnc.push_back(MakeTransition(slot.compressedBitstream.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE));
        preEnc.push_back(MakeTransition(slot.rawMetadata.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE));

        if (requireTextureArrays_)
        {
            preEnc.push_back(MakeTransition(dpbArray_.Get(), reconDpbIdx, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE));
            preEnc.push_back(MakeTransition(dpbArray_.Get(), reconDpbIdx + kDpbCount, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE));
            if (!isIdr)
            {
                preEnc.push_back(MakeTransition(dpbArray_.Get(), refDpbIdx, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ));
                preEnc.push_back(MakeTransition(dpbArray_.Get(), refDpbIdx + kDpbCount, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ));
            }
        }
        else
        {
            preEnc.push_back(MakeTransition(reconTex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE));
            if (!isIdr)
                preEnc.push_back(MakeTransition(refTex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ));
        }

        encCmdList_->ResourceBarrier(static_cast<UINT>(preEnc.size()), preEnc.data());

        D3D12_VIDEO_ENCODER_REFERENCE_PICTURE_DESCRIPTOR_H264 refDesc{};
        UINT list0RefIndex = 0;

        D3D12_VIDEO_ENCODER_PICTURE_CONTROL_CODEC_DATA_H264 picH264{};
        picH264.Flags = D3D12_VIDEO_ENCODER_PICTURE_CONTROL_CODEC_DATA_H264_FLAG_NONE;
        picH264.FrameType = isIdr ? D3D12_VIDEO_ENCODER_FRAME_TYPE_H264_IDR_FRAME : D3D12_VIDEO_ENCODER_FRAME_TYPE_H264_P_FRAME;
        picH264.pic_parameter_set_id = 0;
        picH264.idr_pic_id = isIdr ? idrPicId_ : 0u;
        picH264.PictureOrderCountNumber = poc;
        picH264.FrameDecodingOrderNumber = frameNum;
        picH264.TemporalLayerIndex = 0;

        D3D12_VIDEO_ENCODER_ENCODEFRAME_INPUT_ARGUMENTS inArgs{};
        inArgs.SequenceControlDesc.Flags = D3D12_VIDEO_ENCODER_SEQUENCE_CONTROL_FLAG_NONE;
        inArgs.SequenceControlDesc.IntraRefreshConfig = { D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE_NONE, 0 };
        inArgs.SequenceControlDesc.RateControl.Mode = rateControlMode_;
        inArgs.SequenceControlDesc.RateControl.Flags = rateControlFlags_;
        inArgs.SequenceControlDesc.RateControl.TargetFrameRate = { fpsNum_, fpsDen_ };
        if (useRateControlExt1_)
        {
            if (rateControlMode_ == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR)
            {
                inArgs.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(vbr1Config_);
                inArgs.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_VBR1 = &vbr1Config_;
            }
            else if (rateControlMode_ == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR)
            {
                inArgs.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(cbr1Config_);
                inArgs.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_CBR1 = &cbr1Config_;
            }
            else
            {
                inArgs.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(cqp1Config_);
                inArgs.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_CQP1 = &cqp1Config_;
            }
        }
        else if (rateControlMode_ == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR)
        {
            inArgs.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(vbrConfig_);
            inArgs.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_VBR = &vbrConfig_;
        }
        else if (rateControlMode_ == D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR)
        {
            inArgs.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(cbrConfig_);
            inArgs.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_CBR = &cbrConfig_;
        }
        else
        {
            inArgs.SequenceControlDesc.RateControl.ConfigParams.DataSize = sizeof(cqpConfig_);
            inArgs.SequenceControlDesc.RateControl.ConfigParams.pConfiguration_CQP = &cqpConfig_;
        }
        inArgs.SequenceControlDesc.PictureTargetResolution = { width_, height_ };
        inArgs.SequenceControlDesc.SelectedLayoutMode = D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE_FULL_FRAME;
        inArgs.SequenceControlDesc.CodecGopSequence.DataSize = sizeof(h264Gop_);
        inArgs.SequenceControlDesc.CodecGopSequence.pH264GroupOfPictures = &h264Gop_;

        if (!isIdr)
        {
            refDesc.ReconstructedPictureResourceIndex = 0;
            refDesc.IsLongTermReference = FALSE;
            refDesc.LongTermPictureIdx = 0;
            refDesc.PictureOrderCountNumber = prevPoc_;
            refDesc.FrameDecodingOrderNumber = prevFrameNum_;
            refDesc.TemporalLayerIndex = 0;

            picH264.List0ReferenceFramesCount = 1;
            picH264.pList0ReferenceFrames = &list0RefIndex;
            picH264.ReferenceFramesReconPictureDescriptorsCount = 1;
            picH264.pReferenceFramesReconPictureDescriptors = &refDesc;

            inArgs.PictureControlDesc.ReferenceFrames.NumTexture2Ds = 1;
            inArgs.PictureControlDesc.ReferenceFrames.ppTexture2Ds = &refTex;
            inArgs.PictureControlDesc.ReferenceFrames.pSubresources = &refSubres;
        }

        inArgs.PictureControlDesc.IntraRefreshFrameIndex = 0;
        inArgs.PictureControlDesc.Flags = D3D12_VIDEO_ENCODER_PICTURE_CONTROL_FLAG_USED_AS_REFERENCE_PICTURE;
        inArgs.PictureControlDesc.PictureControlCodecData.DataSize = sizeof(picH264);
        inArgs.PictureControlDesc.PictureControlCodecData.pH264PicData = &picH264;
        inArgs.pInputFrame = nv12Tex;
        inArgs.InputFrameSubresource = 0;
        inArgs.CurrentFrameBitstreamMetadataSize = 0;

        D3D12_VIDEO_ENCODER_ENCODEFRAME_OUTPUT_ARGUMENTS outArgs{};
        outArgs.Bitstream.pBuffer = slot.compressedBitstream.Get();
        outArgs.Bitstream.FrameStartOffset = 0;
        outArgs.ReconstructedPicture.pReconstructedPicture = reconTex;
        outArgs.ReconstructedPicture.ReconstructedPictureSubresource = reconSubres;
        outArgs.EncoderOutputMetadata.pBuffer = slot.rawMetadata.Get();
        outArgs.EncoderOutputMetadata.Offset = 0;

        encCmdList_->EncodeFrame(videoEncoder_.Get(), videoEncoderHeap_.Get(), &inArgs, &outArgs);

        const auto metaToRead = MakeTransition(
            slot.rawMetadata.Get(),
            D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
            D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE,
            D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ);
        encCmdList_->ResourceBarrier(1, &metaToRead);

        D3D12_VIDEO_ENCODER_RESOLVE_METADATA_INPUT_ARGUMENTS resolveIn{};
        resolveIn.EncoderCodec = D3D12_VIDEO_ENCODER_CODEC_H264;
        resolveIn.EncoderProfile.DataSize = sizeof(h264Profile_);
        resolveIn.EncoderProfile.pH264Profile = &h264Profile_;
        resolveIn.EncoderInputFormat = DXGI_FORMAT_NV12;
        resolveIn.EncodedPictureEffectiveResolution = { width_, height_ };
        resolveIn.HWLayoutMetadata.pBuffer = slot.rawMetadata.Get();
        resolveIn.HWLayoutMetadata.Offset = 0;

        D3D12_VIDEO_ENCODER_RESOLVE_METADATA_OUTPUT_ARGUMENTS resolveOut{};
        resolveOut.ResolvedLayoutMetadata.pBuffer = slot.resolvedMetadata.Get();
        resolveOut.ResolvedLayoutMetadata.Offset = 0;

        encCmdList_->ResolveEncoderOutputMetadata(&resolveIn, &resolveOut);

        std::vector<D3D12_RESOURCE_BARRIER> postEnc;
        postEnc.reserve(8);
        postEnc.push_back(MakeTransition(nv12Tex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATE_COMMON));
        postEnc.push_back(MakeTransition(slot.compressedBitstream.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE, D3D12_RESOURCE_STATE_COMMON));
        postEnc.push_back(MakeTransition(slot.rawMetadata.Get(), D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATE_COMMON));

        if (requireTextureArrays_)
        {
            postEnc.push_back(MakeTransition(dpbArray_.Get(), reconDpbIdx, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE, D3D12_RESOURCE_STATE_COMMON));
            postEnc.push_back(MakeTransition(dpbArray_.Get(), reconDpbIdx + kDpbCount, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE, D3D12_RESOURCE_STATE_COMMON));
            if (!isIdr)
            {
                postEnc.push_back(MakeTransition(dpbArray_.Get(), refDpbIdx, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATE_COMMON));
                postEnc.push_back(MakeTransition(dpbArray_.Get(), refDpbIdx + kDpbCount, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATE_COMMON));
            }
        }
        else
        {
            postEnc.push_back(MakeTransition(reconTex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE, D3D12_RESOURCE_STATE_COMMON));
            if (!isIdr)
                postEnc.push_back(MakeTransition(refTex, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATE_COMMON));
        }

        encCmdList_->ResourceBarrier(static_cast<UINT>(postEnc.size()), postEnc.data());

        hr = encCmdList_->Close();
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"encCmdList::Close", hr);
            return hr;
        }

        ID3D12CommandList* encLists[] = { encCmdList_.Get() };
        encQueue_->ExecuteCommandLists(1, encLists);
        ++encFenceValue_;
        hr = encQueue_->Signal(encFence_.Get(), encFenceValue_);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"encQueue::Signal", hr);
            return hr;
        }

        nv12LastEncFence_[nv12Idx] = encFenceValue_;
        slot.frameIndex = currentFrameIndex_;
        slot.isIdr = isIdr;
        slot.encFenceValue = encFenceValue_;
        slot.pendingEncode = true;
        encodeOrder_.push_back(slotIdx);

        prevFrameNum_ = frameNum;
        prevPoc_ = poc;
        ++frameInGop_;
        ++currentFrameIndex_;
        ++totalFrames_;
        return S_OK;
    }

    HRESULT D3D12H264Encoder::PumpCompleted(std::wstring& errorOut)
    {
        while (!copyOrder_.empty())
        {
            const uint32_t idx = copyOrder_.front();
            if (copyFence_->GetCompletedValue() < slots_[idx].copyFenceValue)
                break;
            HRESULT hr = FlushNextCopy(errorOut);
            if (FAILED(hr))
                return hr;
        }

        while (!encodeOrder_.empty())
        {
            const uint32_t idx = encodeOrder_.front();
            if (encFence_->GetCompletedValue() < slots_[idx].encFenceValue)
                break;
            HRESULT hr = FlushNextEncode(errorOut);
            if (FAILED(hr))
                return hr;
        }

        return S_OK;
    }

    HRESULT D3D12H264Encoder::WaitForSlotAvailable(uint32_t slotIdx, std::wstring& errorOut)
    {
        while (slots_[slotIdx].pendingCopy)
        {
            HRESULT hr = FlushNextCopy(errorOut);
            if (FAILED(hr))
                return hr;
        }

        while (slots_[slotIdx].pendingEncode)
        {
            HRESULT hr = FlushNextEncode(errorOut);
            if (FAILED(hr))
                return hr;
            while (slots_[slotIdx].pendingCopy)
            {
                hr = FlushNextCopy(errorOut);
                if (FAILED(hr))
                    return hr;
            }
        }

        return S_OK;
    }

    HRESULT D3D12H264Encoder::FlushNextEncode(std::wstring& errorOut)
    {
        if (encodeOrder_.empty())
            return S_OK;

        const uint32_t slotIdx = encodeOrder_.front();
        auto& slot = slots_[slotIdx];

        HRESULT hr = WaitFence(encFence_.Get(), encEvent_, slot.encFenceValue, errorOut);
        if (FAILED(hr))
            return hr;

        encodeOrder_.pop_front();
        slot.pendingEncode = false;

        D3D12_RANGE readRange{ 0, static_cast<SIZE_T>(resolvedMetadataBufferSize_) };
        void* mapped = nullptr;
        hr = slot.resolvedMetadata->Map(0, &readRange, &mapped);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"resolvedMetadata::Map", hr);
            return hr;
        }

        D3D12_VIDEO_ENCODER_OUTPUT_METADATA meta{};
        std::memcpy(&meta, mapped, sizeof(meta));

        slot.subregionRanges.clear();
        uint64_t endOffset = 0;

        if (meta.EncodeErrorFlags == 0)
        {
            const uint64_t count = std::min<uint64_t>(meta.WrittenSubregionsCount, maxSubregions_);
            const auto* subs = reinterpret_cast<const D3D12_VIDEO_ENCODER_FRAME_SUBREGION_METADATA*>(
                static_cast<const uint8_t*>(mapped) + sizeof(D3D12_VIDEO_ENCODER_OUTPUT_METADATA));
            uint64_t cursor = 0;
            for (uint64_t i = 0; i < count; ++i)
            {
                cursor += subs[i].bStartOffset;
                if (subs[i].bSize > 0)
                    slot.subregionRanges.emplace_back(cursor, subs[i].bSize);
                cursor += subs[i].bSize;
            }
            endOffset = std::max(cursor, meta.EncodedBitstreamWrittenBytesCount);
            if (slot.subregionRanges.empty() && meta.EncodedBitstreamWrittenBytesCount > 0)
                slot.subregionRanges.emplace_back(0, meta.EncodedBitstreamWrittenBytesCount);
        }

        D3D12_RANGE emptyWrite{ 0, 0 };
        slot.resolvedMetadata->Unmap(0, &emptyWrite);

        if (meta.EncodeErrorFlags != 0)
        {
            wchar_t buf[128];
            swprintf_s(buf, L"D3D12 EncodeFrame reported error flags 0x%llX", static_cast<unsigned long long>(meta.EncodeErrorFlags));
            errorOut = buf;
            return E_FAIL;
        }

        if (endOffset > bitstreamBufferSize_)
        {
            errorOut = L"Encoded bitstream exceeded allocated buffer capacity";
            return E_OUTOFMEMORY;
        }

        slot.copyBytes = endOffset;
        slot.writtenSubregions = slot.subregionRanges.size();

        if (endOffset == 0)
        {
            while (!copyOrder_.empty())
            {
                hr = FlushNextCopy(errorOut);
                if (FAILED(hr))
                    return hr;
            }
            if (packetCallback_)
            {
                packetCallback_(packetUserData_, slot.frameIndex, slot.isIdr ? 1 : 0, nullptr, 0);
                return S_OK;
            }
            return muxer_.WriteVideoFrame(nullptr, 0, slot.frameIndex, slot.isIdr, errorOut);
        }

        hr = slot.copyAllocator->Reset();
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"copyAllocator::Reset", hr);
            return hr;
        }
        hr = copyCmdList_->Reset(slot.copyAllocator.Get(), nullptr);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"copyCmdList::Reset", hr);
            return hr;
        }

        copyCmdList_->CopyBufferRegion(slot.bitstreamReadback.Get(), 0, slot.compressedBitstream.Get(), 0, endOffset);

        hr = copyCmdList_->Close();
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"copyCmdList::Close", hr);
            return hr;
        }

        ID3D12CommandList* copyLists[] = { copyCmdList_.Get() };
        copyQueue_->ExecuteCommandLists(1, copyLists);
        ++copyFenceValue_;
        hr = copyQueue_->Signal(copyFence_.Get(), copyFenceValue_);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"copyQueue::Signal", hr);
            return hr;
        }

        slot.copyFenceValue = copyFenceValue_;
        slot.pendingCopy = true;
        copyOrder_.push_back(slotIdx);
        return S_OK;
    }

    HRESULT D3D12H264Encoder::FlushNextCopy(std::wstring& errorOut)
    {
        if (copyOrder_.empty())
            return S_OK;

        const uint32_t slotIdx = copyOrder_.front();
        auto& slot = slots_[slotIdx];

        HRESULT hr = WaitFence(copyFence_.Get(), copyEvent_, slot.copyFenceValue, errorOut);
        if (FAILED(hr))
            return hr;

        copyOrder_.pop_front();
        slot.pendingCopy = false;

        D3D12_RANGE readRange{ 0, static_cast<SIZE_T>(slot.copyBytes) };
        void* mapped = nullptr;
        hr = slot.bitstreamReadback->Map(0, &readRange, &mapped);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"bitstreamReadback::Map", hr);
            return hr;
        }

        const auto* base = static_cast<const uint8_t*>(mapped);
        if (slot.subregionRanges.size() == 1)
        {
            const auto [offset, size] = slot.subregionRanges[0];
            if (packetCallback_)
            {
                packetCallback_(packetUserData_, slot.frameIndex, slot.isIdr ? 1 : 0, base + offset, static_cast<uint32_t>(size));
                hr = S_OK;
            }
            else
            {
                hr = muxer_.WriteVideoFrame(base + offset, static_cast<size_t>(size), slot.frameIndex, slot.isIdr, errorOut);
            }
        }
        else
        {
            nalScratch_.clear();
            for (const auto& [offset, size] : slot.subregionRanges)
                nalScratch_.insert(nalScratch_.end(), base + offset, base + offset + size);
            if (packetCallback_)
            {
                packetCallback_(packetUserData_, slot.frameIndex, slot.isIdr ? 1 : 0, nalScratch_.data(), static_cast<uint32_t>(nalScratch_.size()));
                hr = S_OK;
            }
            else
            {
                hr = muxer_.WriteVideoFrame(nalScratch_.data(), nalScratch_.size(), slot.frameIndex, slot.isIdr, errorOut);
            }
        }

        D3D12_RANGE emptyWrite{ 0, 0 };
        slot.bitstreamReadback->Unmap(0, &emptyWrite);
        return hr;
    }

    HRESULT D3D12H264Encoder::WriteAudioFloat(const float* samples, uint32_t sampleCount, std::wstring& errorOut)
    {
        return muxer_.WriteAudioFloat(samples, sampleCount, errorOut);
    }

    HRESULT D3D12H264Encoder::Finalize(std::wstring& errorOut)
    {
        if (finalized_)
            return S_OK;
        finalized_ = true;

        HRESULT firstHr = FlushChunk(errorOut);

        if (vpFence_ && vpFenceValue_ > 0)
            WaitFence(vpFence_.Get(), vpEvent_, vpFenceValue_, errorOut);
        if (encFence_ && encFenceValue_ > 0)
            WaitFence(encFence_.Get(), encEvent_, encFenceValue_, errorOut);
        if (copyFence_ && copyFenceValue_ > 0)
            WaitFence(copyFence_.Get(), copyEvent_, copyFenceValue_, errorOut);

        if (packetCallback_)
            return firstHr;

        HRESULT muxHr = muxer_.Finalize(errorOut);
        return FAILED(firstHr) ? firstHr : muxHr;
    }

    HRESULT D3D12H264Encoder::WaitFence(ID3D12Fence* fence, HANDLE eventHandle, uint64_t value, std::wstring& errorOut)
    {
        if (!fence || value == 0)
            return S_OK;
        if (fence->GetCompletedValue() >= value)
            return S_OK;

        HRESULT hr = fence->SetEventOnCompletion(value, eventHandle);
        if (FAILED(hr))
        {
            errorOut = FormatHr(L"ID3D12Fence::SetEventOnCompletion", hr);
            return hr;
        }

        const DWORD waitResult = WaitForSingleObject(eventHandle, 30000);
        if (waitResult != WAIT_OBJECT_0)
        {
            errorOut = L"Timed out waiting for D3D12 fence";
            return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        }

        return S_OK;
    }

    void D3D12H264Encoder::Cleanup()
    {
        std::wstring ignored;
        if (vpFence_ && vpFenceValue_ > 0 && vpEvent_)
            WaitFence(vpFence_.Get(), vpEvent_, vpFenceValue_, ignored);
        if (encFence_ && encFenceValue_ > 0 && encEvent_)
            WaitFence(encFence_.Get(), encEvent_, encFenceValue_, ignored);
        if (copyFence_ && copyFenceValue_ > 0 && copyEvent_)
            WaitFence(copyFence_.Get(), copyEvent_, copyFenceValue_, ignored);

        for (auto& slot : slots_)
            slot = {};

        d3d12SharedFence_.Reset();
        d3d11Fence_.Reset();
        d3d11Context4_.Reset();
        d3d11Device5_.Reset();
        d3d11Device_.Reset();

        for (auto& tex : dpbTextures_)
            tex.Reset();
        dpbArray_.Reset();

        videoEncoderHeap_.Reset();
        videoEncoder_.Reset();
        videoProcessor_.Reset();
        copyCmdList_.Reset();
        encCmdList_.Reset();
        vpCmdList_.Reset();
        copyQueue_.Reset();
        encQueue_.Reset();
        vpQueue_.Reset();
        copyFence_.Reset();
        encFence_.Reset();
        vpFence_.Reset();
        videoDevice_.Reset();
        device_.Reset();

        if (vpEvent_)
        {
            CloseHandle(vpEvent_);
            vpEvent_ = nullptr;
        }
        if (encEvent_)
        {
            CloseHandle(encEvent_);
            encEvent_ = nullptr;
        }
        if (copyEvent_)
        {
            CloseHandle(copyEvent_);
            copyEvent_ = nullptr;
        }
    }
}
