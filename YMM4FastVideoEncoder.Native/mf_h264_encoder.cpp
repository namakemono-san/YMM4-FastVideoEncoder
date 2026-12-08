#include "mf_h264_encoder.h"

#include <algorithm>
#include <codecapi.h>
#include <combaseapi.h>
#include <dxgi1_4.h>
#include <exception>
#include <format>
#include <memory>
#include <mfapi.h>
#include <mferror.h>
#include <thread>

namespace fve
{
    namespace
    {
        using Microsoft::WRL::ComPtr;

        using mft_enum2_fn = HRESULT(STDAPICALLTYPE*)(
            GUID,
            UINT32,
            const MFT_REGISTER_TYPE_INFO*,
            const MFT_REGISTER_TYPE_INFO*,
            IMFAttributes*,
            IMFActivate***,
            UINT32*);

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

        bool same_luid(const LUID& a, const LUID& b) noexcept
        {
            return a.HighPart == b.HighPart && a.LowPart == b.LowPart;
        }

        HRESULT adapter_luid_of(ID3D11Device* device, LUID& luid_out, std::wstring& name_out, std::wstring& error_out)
        {
            ComPtr<IDXGIDevice> dxgi_device;
            HRESULT hr = device->QueryInterface(IID_PPV_ARGS(&dxgi_device));
            if (FAILED(hr))
            {
                error_out = format_hr(L"ID3D11Device::QueryInterface(IDXGIDevice)", hr);
                return hr;
            }

            ComPtr<IDXGIAdapter> adapter;
            if (FAILED(hr = dxgi_device->GetAdapter(&adapter)))
            {
                error_out = format_hr(L"IDXGIDevice::GetAdapter", hr);
                return hr;
            }

            DXGI_ADAPTER_DESC desc{};
            if (FAILED(hr = adapter->GetDesc(&desc)))
            {
                error_out = format_hr(L"IDXGIAdapter::GetDesc", hr);
                return hr;
            }

            luid_out = desc.AdapterLuid;
            name_out = desc.Description;
            return S_OK;
        }

        HRESULT set_codec_value(ICodecAPI* api, const GUID& key, const VARTYPE type, const uint64_t value) noexcept
        {
            if (!api)
                return E_NOINTERFACE;

            VARIANT v;
            VariantInit(&v);
            v.vt = type;
            if (type == VT_UI8)
                v.ullVal = value;
            else if (type == VT_BOOL)
                v.boolVal = value != 0 ? VARIANT_TRUE : VARIANT_FALSE;
            else
                v.ulVal = static_cast<ULONG>(value);
            return api->SetValue(&key, &v);
        }

        HRESULT set_color_attributes(IMFMediaType* type)
        {
            HRESULT hr = type->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
            if (SUCCEEDED(hr))
                hr = type->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
            if (SUCCEEDED(hr))
                hr = type->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
            if (SUCCEEDED(hr))
                hr = type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
            return hr;
        }

        struct nal_unit
        {
            const uint8_t* data = nullptr;
            size_t size = 0;
            uint8_t type = 0;
        };

        template <typename Fn>
        void for_each_nal(const uint8_t* data, const size_t size, const bool is_hevc, Fn&& fn)
        {
            size_t i = 0;
            auto find_start = [&](size_t from, size_t& prefix) -> size_t {
                for (size_t p = from; p + 3 <= size; ++p)
                {
                    if (data[p] == 0 && data[p + 1] == 0)
                    {
                        if (data[p + 2] == 1)
                        {
                            prefix = 3;
                            return p;
                        }
                        if (p + 4 <= size && data[p + 2] == 0 && data[p + 3] == 1)
                        {
                            prefix = 4;
                            return p;
                        }
                    }
                }
                prefix = 0;
                return size;
            };

            size_t prefix = 0;
            i = find_start(0, prefix);
            while (i < size)
            {
                const size_t payload = i + prefix;
                size_t next_prefix = 0;
                size_t next = find_start(payload, next_prefix);
                size_t end = next;
                while (end > payload && data[end - 1] == 0 && next < size)
                    --end;
                if (end > payload)
                {
                    const uint8_t nal_type = is_hevc
                        ? static_cast<uint8_t>((data[payload] >> 1) & 0x3Fu)
                        : static_cast<uint8_t>(data[payload] & 0x1Fu);
                    fn(nal_unit{ data + payload, end - payload, nal_type });
                }
                i = next;
                prefix = next_prefix;
            }
        }

        void parse_hevc_sps_profile_level(const uint8_t* nal_data, const size_t nal_size, uint32_t& profile_out, uint32_t& level_out) noexcept
        {
            if (nal_size < 15)
                return;

            uint8_t rbsp[16]{};
            size_t rbsp_len = 0;
            int zero_count = 0;
            for (size_t i = 2; i < nal_size && rbsp_len < sizeof(rbsp); ++i)
            {
                const uint8_t b = nal_data[i];
                if (zero_count == 2 && b == 0x03)
                {
                    zero_count = 0;
                    continue;
                }
                rbsp[rbsp_len++] = b;
                zero_count = b == 0 ? zero_count + 1 : 0;
            }

            if (rbsp_len >= 13)
            {
                const uint32_t profile = rbsp[1] & 0x1Fu;
                if (profile > 0)
                    profile_out = profile;
                if (rbsp[12] > 0)
                    level_out = rbsp[12];
            }
        }

        void append_nal(std::vector<uint8_t>& out, const nal_unit& nal)
        {
            constexpr uint8_t start_code[] = { 0x00, 0x00, 0x00, 0x01 };
            out.insert(out.end(), std::begin(start_code), std::end(start_code));
            out.insert(out.end(), nal.data, nal.data + nal.size);
        }

        struct com_apartment
        {
            bool initialized = false;
            bool sta = false;

            com_apartment()
            {
                const HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
                if (SUCCEEDED(hr))
                    initialized = true;
                else if (hr == RPC_E_CHANGED_MODE)
                    sta = true;
            }

            ~com_apartment()
            {
                if (initialized)
                    CoUninitialize();
            }

            com_apartment(const com_apartment&) = delete;
            com_apartment& operator=(const com_apartment&) = delete;
            com_apartment(com_apartment&&) = delete;
            com_apartment& operator=(com_apartment&&) = delete;
        };

        template <typename Fn>
        HRESULT run_in_mta(Fn&& fn)
        {
            {
                const com_apartment apartment;
                if (!apartment.sta)
                    return fn();
            }

            HRESULT result = E_FAIL;
            std::exception_ptr failure;
            std::thread worker([&] {
                try
                {
                    const com_apartment apartment;
                    result = fn();
                }
                catch (...)
                {
                    failure = std::current_exception();
                }
            });
            worker.join();
            if (failure)
                std::rethrow_exception(failure);
            return result;
        }

        void __cdecl discard_packet(void*, uint64_t, int32_t, const uint8_t*, uint32_t)
        {
        }

        void copy_name(wchar_t (&dest)[128], const std::wstring& src) noexcept
        {
            const size_t n = std::min(src.size(), std::size(dest) - 1);
            if (n > 0)
                std::wmemcpy(dest, src.data(), n);
            dest[n] = L'\0';
        }

        HRESULT enumerate_activates(
            const LUID* luid,
            const bool is_hevc,
            std::vector<ComPtr<IMFActivate>>& out,
            std::wstring& error_out)
        {
            const MFT_REGISTER_TYPE_INFO input_info{ MFMediaType_Video, MFVideoFormat_NV12 };
            const MFT_REGISTER_TYPE_INFO output_info{ MFMediaType_Video, is_hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264 };
            constexpr UINT32 flags = MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER;

            IMFActivate** activates = nullptr;
            UINT32 count = 0;
            HRESULT hr = E_NOTIMPL;
            bool filtered_by_enum2 = false;
            if (luid)
            {
                const HMODULE mfplat = GetModuleHandleW(L"mfplat.dll");
                const auto enum2 = mfplat
                    ? reinterpret_cast<mft_enum2_fn>(reinterpret_cast<void*>(GetProcAddress(mfplat, "MFTEnum2")))
                    : nullptr;
                if (enum2)
                {
                    ComPtr<IMFAttributes> attributes;
                    hr = MFCreateAttributes(&attributes, 1);
                    if (SUCCEEDED(hr))
                        hr = attributes->SetBlob(MFT_ENUM_ADAPTER_LUID, reinterpret_cast<const UINT8*>(luid), sizeof(LUID));
                    if (SUCCEEDED(hr))
                        hr = enum2(MFT_CATEGORY_VIDEO_ENCODER, flags, &input_info, &output_info, attributes.Get(), &activates, &count);
                    filtered_by_enum2 = SUCCEEDED(hr);
                }
            }

            if (!filtered_by_enum2)
            {
                hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, flags, &input_info, &output_info, &activates, &count);
                if (FAILED(hr))
                {
                    error_out = format_hr(is_hevc ? L"MFTEnumEx(hardware HEVC encoder)" : L"MFTEnumEx(hardware H.264 encoder)", hr);
                    return hr;
                }
            }

            std::vector<ComPtr<IMFActivate>> all;
            for (UINT32 i = 0; i < count; ++i)
            {
                all.emplace_back(activates[i]);
                activates[i]->Release();
            }
            CoTaskMemFree(activates);

            if (luid && !filtered_by_enum2)
            {
                bool any_luid = false;
                for (const auto& activate : all)
                {
                    LUID candidate{};
                    UINT32 blob_size = 0;
                    if (SUCCEEDED(activate->GetBlob(MFT_ENUM_ADAPTER_LUID, reinterpret_cast<UINT8*>(&candidate), sizeof(candidate), &blob_size))
                        && blob_size == sizeof(LUID))
                    {
                        any_luid = true;
                        if (same_luid(candidate, *luid))
                            out.push_back(activate);
                    }
                }
                if (!any_luid)
                    out = std::move(all);
            }
            else
            {
                out = std::move(all);
            }

            if (out.empty())
            {
                error_out = is_hevc
                    ? L"No hardware HEVC encoder MFT was found for the adapter"
                    : L"No hardware H.264 encoder MFT was found for the adapter";
                return MF_E_TOPO_CODEC_NOT_FOUND;
            }
            return S_OK;
        }

        HRESULT probe_mf_codec_support(
            ID3D11Device* dx11_device,
            const uint32_t width,
            const uint32_t height,
            const uint32_t fps_num,
            const uint32_t fps_den,
            const uint32_t max_sessions,
            const bool is_hevc,
            fve_mf_probe_result& result,
            std::wstring& error_out)
        {
            return run_in_mta([&]() -> HRESULT {
                result = {};
                const uint32_t safe_fps_num = fps_num > 0 ? fps_num : 60u;
                const uint32_t safe_fps_den = fps_den > 0 ? fps_den : 1u;
                const uint64_t pixels_per_sec = static_cast<uint64_t>(width) * height * safe_fps_num / safe_fps_den;
                const uint64_t target = std::clamp(pixels_per_sec / 10ull, 2000000ull, 50000000ull);
                const fve_encoder_config config{
                    .target_bitrate = target,
                    .peak_bitrate = target + target / 2ull,
                    .dx11_device = dx11_device,
                    .output_path = nullptr,
                    .width = width,
                    .height = height,
                    .fps_num = safe_fps_num,
                    .fps_den = safe_fps_den,
                    .audio_sample_rate = 0,
                    .audio_channels = 0,
                    .audio_bitrate = 0,
                    .gop_length = std::clamp(safe_fps_num / safe_fps_den * 2u, 30u, 120u),
                    .qp = 20,
                    .flags = fve_rc_mode_vbr | (is_hevc ? fve_flag_codec_hevc : 0u)
                };

                std::vector<std::unique_ptr<mf_h264_encoder>> sessions;
                const uint32_t wanted = std::clamp(max_sessions, 1u, 8u);
                HRESULT first_hr = S_OK;
                for (uint32_t i = 0; i < wanted; ++i)
                {
                    auto session = std::make_unique<mf_h264_encoder>();
                    std::vector<uint8_t> sps_pps;
                    uint32_t profile = 0;
                    uint32_t level = 0;
                    std::wstring session_error;
                    const HRESULT hr = session->initialize_packet_mode(config, discard_packet, nullptr, sps_pps, profile, level, session_error);
                    if (FAILED(hr))
                    {
                        if (i == 0)
                        {
                            first_hr = hr;
                            error_out = session_error;
                            copy_name(result.adapter_name, session->adapter_name());
                            copy_name(result.encoder_name, session->encoder_name());
                        }
                        break;
                    }
                    sessions.push_back(std::move(session));
                }

                result.max_sessions = static_cast<uint32_t>(sessions.size());
                result.supported = sessions.empty() ? 0 : 1;
                result.hresult = sessions.empty() ? first_hr : S_OK;
                if (!sessions.empty())
                {
                    copy_name(result.adapter_name, sessions.front()->adapter_name());
                    copy_name(result.encoder_name, sessions.front()->encoder_name());
                }
                return sessions.empty() ? first_hr : S_OK;
            });
        }
    }

    uint32_t enum_adapter_names(std::wstring& names_out)
    {
        names_out.clear();
        ComPtr<IDXGIFactory1> factory;
        if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))
            return 0;

        uint32_t count = 0;
        for (UINT i = 0;; ++i)
        {
            ComPtr<IDXGIAdapter1> adapter;
            if (factory->EnumAdapters1(i, &adapter) == DXGI_ERROR_NOT_FOUND)
                break;

            DXGI_ADAPTER_DESC1 desc{};
            if (FAILED(adapter->GetDesc1(&desc)) || (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                continue;

            if (!names_out.empty())
                names_out += L"; ";
            names_out += desc.Description;
            ++count;
        }
        return count;
    }

    HRESULT probe_mf_h264_support(
        ID3D11Device* dx11_device,
        const uint32_t width,
        const uint32_t height,
        const uint32_t fps_num,
        const uint32_t fps_den,
        const uint32_t max_sessions,
        fve_mf_probe_result& result,
        std::wstring& error_out)
    {
        return probe_mf_codec_support(dx11_device, width, height, fps_num, fps_den, max_sessions, false, result, error_out);
    }

    HRESULT probe_mf_hevc_support(
        ID3D11Device* dx11_device,
        const uint32_t width,
        const uint32_t height,
        const uint32_t fps_num,
        const uint32_t fps_den,
        const uint32_t max_sessions,
        fve_mf_probe_result& result,
        std::wstring& error_out)
    {
        return probe_mf_codec_support(dx11_device, width, height, fps_num, fps_den, max_sessions, true, result, error_out);
    }

    mf_h264_encoder::~mf_h264_encoder()
    {
        cleanup();
    }

    HRESULT mf_h264_encoder::initialize(const fve_encoder_config& config, std::wstring& error_out)
    {
        if (!config.output_path || config.output_path[0] == L'\0')
        {
            error_out = L"Output path is required";
            return E_INVALIDARG;
        }

        if (const HRESULT hr = initialize_core(config, error_out); FAILED(hr))
            return hr;

        const mf_muxer_config mux_config{
            .output_path = config.output_path,
            .sps_pps_annex_b = sps_pps_,
            .video_bitrate = target_bitrate_,
            .width = width_,
            .height = height_,
            .fps_num = fps_num_,
            .fps_den = fps_den_,
            .profile_idc = profile_idc_,
            .level_idc = level_idc_,
            .audio_sample_rate = config.audio_sample_rate,
            .audio_channels = config.audio_channels,
            .audio_bitrate = config.audio_bitrate,
            .audio_passthrough = (config.flags & fve_flag_audio_aac_passthrough) != 0 ? 1u : 0u,
            .is_hevc = is_hevc_ ? 1u : 0u
        };

        const HRESULT hr = muxer_.initialize(mux_config, error_out);
        muxer_ready_ = SUCCEEDED(hr);
        return hr;
    }

    HRESULT mf_h264_encoder::initialize_packet_mode(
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
        if (const HRESULT hr = initialize_core(config, error_out); FAILED(hr))
            return hr;

        out_sps_pps = sps_pps_;
        out_profile_idc = profile_idc_;
        out_level_idc = level_idc_;
        return S_OK;
    }

    HRESULT mf_h264_encoder::initialize_core(const fve_encoder_config& config, std::wstring& error_out)
    {
        if (config.width == 0 || config.height == 0 || (config.width & 1u) != 0 || (config.height & 1u) != 0)
        {
            error_out = L"Width and height must be positive even numbers";
            return E_INVALIDARG;
        }

        is_hevc_ = (config.flags & fve_flag_codec_hevc) != 0;
        profile_idc_ = is_hevc_ ? 1u : 100u;
        level_idc_ = is_hevc_ ? 123u : 42u;
        width_ = config.width;
        height_ = config.height;
        fps_num_ = config.fps_num > 0 ? config.fps_num : 60u;
        fps_den_ = config.fps_den > 0 ? config.fps_den : 1u;
        gop_length_ = std::clamp(config.gop_length > 0 ? config.gop_length : fps_num_ / fps_den_ * 2u, 1u, 120u);
        target_bitrate_ = config.target_bitrate > 0 ? config.target_bitrate : 12000000ull;
        peak_bitrate_ = config.peak_bitrate > target_bitrate_ ? config.peak_bitrate : target_bitrate_ * 3ull / 2ull;
        qp_ = std::clamp(config.qp > 0 ? config.qp : 20u, 10u, 45u);
        rc_mode_ = config.flags & fve_rc_mode_mask;

        return run_in_mta([&]() -> HRESULT {
            HRESULT hr = MFStartup(MF_VERSION, MFSTARTUP_LITE);
            if (FAILED(hr))
            {
                error_out = format_hr(L"MFStartup", hr);
                return hr;
            }
            mf_started_ = true;

            if (FAILED(hr = create_transform(static_cast<ID3D11Device*>(config.dx11_device), error_out)))
                return hr;
            if (FAILED(hr = create_video_processor(error_out)))
                return hr;
            if (config.dx11_device)
            {
                if (FAILED(hr = bind_source_device(static_cast<ID3D11Device*>(config.dx11_device), error_out)))
                    return hr;
            }
            return capture_parameter_sets(error_out);
        });
    }

    HRESULT mf_h264_encoder::create_transform(ID3D11Device* source_device, std::wstring& error_out)
    {
        HRESULT hr = S_OK;
        if (source_device)
        {
            if (FAILED(hr = adapter_luid_of(source_device, adapter_luid_, adapter_name_, error_out)))
                return hr;
            has_luid_ = true;
        }

        std::vector<ComPtr<IMFActivate>> activates;
        if (FAILED(hr = enumerate_activates(has_luid_ ? &adapter_luid_ : nullptr, is_hevc_, activates, error_out)))
            return hr;

        HRESULT last_hr = MF_E_TOPO_CODEC_NOT_FOUND;
        std::wstring last_error;
        for (const auto& candidate : activates)
        {
            ComPtr<IMFTransform> transform;
            hr = candidate->ActivateObject(IID_PPV_ARGS(&transform));
            if (FAILED(hr))
            {
                last_hr = hr;
                last_error = format_hr(L"IMFActivate::ActivateObject", hr);
                continue;
            }

            ComPtr<IMFAttributes> attributes;
            UINT32 is_async = 0;
            UINT32 d3d11_aware = 0;
            if (FAILED(hr = transform->GetAttributes(&attributes))
                || FAILED(attributes->GetUINT32(MF_TRANSFORM_ASYNC, &is_async)) || !is_async
                || FAILED(attributes->GetUINT32(MF_SA_D3D11_AWARE, &d3d11_aware)) || !d3d11_aware)
            {
                candidate->ShutdownObject();
                last_hr = MF_E_UNSUPPORTED_D3D_TYPE;
                last_error = L"Hardware H.264 encoder MFT is not an async D3D11-aware transform";
                continue;
            }

            if (FAILED(hr = attributes->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE)))
            {
                candidate->ShutdownObject();
                last_hr = hr;
                last_error = format_hr(L"SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK)", hr);
                continue;
            }

            if (!has_luid_)
            {
                LUID luid{};
                UINT32 blob_size = 0;
                if (SUCCEEDED(candidate->GetBlob(MFT_ENUM_ADAPTER_LUID, reinterpret_cast<UINT8*>(&luid), sizeof(luid), &blob_size))
                    && blob_size == sizeof(LUID))
                {
                    adapter_luid_ = luid;
                    has_luid_ = true;
                }
            }

            wchar_t* friendly = nullptr;
            UINT32 friendly_len = 0;
            if (SUCCEEDED(candidate->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &friendly, &friendly_len)) && friendly)
            {
                encoder_name_.assign(friendly, friendly_len);
                CoTaskMemFree(friendly);
            }

            activate_ = candidate;
            transform_ = std::move(transform);
            break;
        }

        if (!transform_)
        {
            error_out = last_error.empty() ? L"No usable hardware H.264 encoder MFT" : last_error;
            return last_hr;
        }

        if (FAILED(hr = transform_.As(&events_)))
        {
            error_out = format_hr(L"QueryInterface(IMFMediaEventGenerator)", hr);
            return hr;
        }
        if (FAILED(hr = Microsoft::WRL::MakeAndInitialize<mf_event_waiter>(&waiter_, events_.Get())))
        {
            error_out = format_hr(L"MakeAndInitialize(mf_event_waiter)", hr);
            return hr;
        }
        (void)transform_.As(&codec_api_);

        DWORD input_ids[1]{};
        DWORD output_ids[1]{};
        hr = transform_->GetStreamIDs(1, input_ids, 1, output_ids);
        if (SUCCEEDED(hr))
        {
            input_stream_id_ = input_ids[0];
            output_stream_id_ = output_ids[0];
        }
        else if (hr != E_NOTIMPL)
        {
            error_out = format_hr(L"IMFTransform::GetStreamIDs", hr);
            return hr;
        }

        if (FAILED(hr = create_device(error_out)))
            return hr;

        hr = transform_->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(device_manager_.Get()));
        if (FAILED(hr))
        {
            error_out = format_hr(L"ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER)", hr);
            return hr;
        }

        (void)configure_codec_api();
        if (FAILED(hr = set_media_types(error_out)))
            return hr;
        (void)configure_codec_api();

        if (FAILED(hr = transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0)))
        {
            error_out = format_hr(L"ProcessMessage(NOTIFY_BEGIN_STREAMING)", hr);
            return hr;
        }
        if (FAILED(hr = transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0)))
        {
            error_out = format_hr(L"ProcessMessage(NOTIFY_START_OF_STREAM)", hr);
            return hr;
        }
        streaming_ = true;
        return S_OK;
    }

    HRESULT mf_h264_encoder::create_device(std::wstring& error_out)
    {
        ComPtr<IDXGIFactory1> factory;
        HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateDXGIFactory1", hr);
            return hr;
        }

        ComPtr<IDXGIAdapter1> adapter;
        if (has_luid_)
        {
            ComPtr<IDXGIFactory4> factory4;
            if (SUCCEEDED(factory.As(&factory4)))
                hr = factory4->EnumAdapterByLuid(adapter_luid_, IID_PPV_ARGS(&adapter));
            else
                hr = E_NOINTERFACE;
            if (FAILED(hr))
            {
                error_out = format_hr(L"EnumAdapterByLuid", hr);
                return hr;
            }
        }
        else
        {
            for (UINT i = 0;; ++i)
            {
                ComPtr<IDXGIAdapter1> candidate;
                if (factory->EnumAdapters1(i, &candidate) == DXGI_ERROR_NOT_FOUND)
                    break;
                DXGI_ADAPTER_DESC1 desc{};
                if (SUCCEEDED(candidate->GetDesc1(&desc)) && (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) == 0)
                {
                    adapter = std::move(candidate);
                    adapter_luid_ = desc.AdapterLuid;
                    has_luid_ = true;
                    break;
                }
            }
            if (!adapter)
            {
                error_out = L"No hardware DXGI adapter was found";
                return DXGI_ERROR_NOT_FOUND;
            }
        }

        DXGI_ADAPTER_DESC1 adapter_desc{};
        if (SUCCEEDED(adapter->GetDesc1(&adapter_desc)))
            adapter_name_ = adapter_desc.Description;

        constexpr D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
        hr = D3D11CreateDevice(
            adapter.Get(),
            D3D_DRIVER_TYPE_UNKNOWN,
            nullptr,
            D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels,
            static_cast<UINT>(std::size(levels)),
            D3D11_SDK_VERSION,
            &device_,
            nullptr,
            &context_);
        if (FAILED(hr))
        {
            error_out = format_hr(L"D3D11CreateDevice(video)", hr);
            return hr;
        }

        ComPtr<ID3D10Multithread> multithread;
        if (SUCCEEDED(device_.As(&multithread)))
            multithread->SetMultithreadProtected(TRUE);

        if (FAILED(hr = device_.As(&video_device_)))
        {
            error_out = format_hr(L"QueryInterface(ID3D11VideoDevice)", hr);
            return hr;
        }
        if (FAILED(hr = context_.As(&video_context_)))
        {
            error_out = format_hr(L"QueryInterface(ID3D11VideoContext)", hr);
            return hr;
        }

        UINT reset_token = 0;
        if (FAILED(hr = MFCreateDXGIDeviceManager(&reset_token, &device_manager_)))
        {
            error_out = format_hr(L"MFCreateDXGIDeviceManager", hr);
            return hr;
        }
        if (FAILED(hr = device_manager_->ResetDevice(device_.Get(), reset_token)))
        {
            error_out = format_hr(L"IMFDXGIDeviceManager::ResetDevice", hr);
            return hr;
        }
        return S_OK;
    }

    HRESULT mf_h264_encoder::configure_codec_api()
    {
        if (!codec_api_)
            return E_NOINTERFACE;

        if (rc_mode_ == fve_rc_mode_cbr)
        {
            (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncCommonRateControlMode, VT_UI4, eAVEncCommonRateControlMode_CBR);
            (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncCommonMeanBitRate, VT_UI4, std::min<uint64_t>(target_bitrate_, 0xFFFFFFFFull));
        }
        else if (rc_mode_ == fve_rc_mode_cqp)
        {
            const uint64_t p_qp = std::min(qp_ + 2u, 51u);
            const uint64_t b_qp = std::min(qp_ + 4u, 51u);
            const uint32_t quality = static_cast<uint32_t>(std::clamp((51 - static_cast<int>(qp_)) * 100 / 51, 1, 100));
            (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncCommonRateControlMode, VT_UI4, eAVEncCommonRateControlMode_Quality);
            (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncCommonQuality, VT_UI4, quality);
            (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncVideoEncodeQP, VT_UI8, qp_);
            (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncVideoEncodeFrameTypeQP, VT_UI8, qp_ | p_qp << 16 | b_qp << 32);
        }
        else
        {
            if (FAILED(set_codec_value(codec_api_.Get(), CODECAPI_AVEncCommonRateControlMode, VT_UI4, eAVEncCommonRateControlMode_PeakConstrainedVBR)))
                (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncCommonRateControlMode, VT_UI4, eAVEncCommonRateControlMode_UnconstrainedVBR);
            (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncCommonMeanBitRate, VT_UI4, std::min<uint64_t>(target_bitrate_, 0xFFFFFFFFull));
            (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncCommonMaxBitRate, VT_UI4, std::min<uint64_t>(peak_bitrate_, 0xFFFFFFFFull));
        }

        (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncMPVGOPSize, VT_UI4, gop_length_);
        (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncMPVDefaultBPictureCount, VT_UI4, 0);
        if (!is_hevc_)
            (void)set_codec_value(codec_api_.Get(), CODECAPI_AVEncH264CABACEnable, VT_BOOL, 1);
        return S_OK;
    }

    HRESULT mf_h264_encoder::set_media_types(std::wstring& error_out)
    {
        HRESULT hr = E_FAIL;
        if (is_hevc_)
        {
            constexpr UINT32 hevc_profiles[] = { eAVEncH265VProfile_Main_420_8, 0u };
            for (const UINT32 profile : hevc_profiles)
            {
                ComPtr<IMFMediaType> output_type;
                if (FAILED(hr = MFCreateMediaType(&output_type)))
                    break;
                hr = output_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                if (SUCCEEDED(hr))
                    hr = output_type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_HEVC);
                if (SUCCEEDED(hr))
                    hr = output_type->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(std::min<uint64_t>(target_bitrate_, 0xFFFFFFFFull)));
                if (SUCCEEDED(hr))
                    hr = MFSetAttributeSize(output_type.Get(), MF_MT_FRAME_SIZE, width_, height_);
                if (SUCCEEDED(hr))
                    hr = MFSetAttributeRatio(output_type.Get(), MF_MT_FRAME_RATE, fps_num_, fps_den_);
                if (SUCCEEDED(hr))
                    hr = MFSetAttributeRatio(output_type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
                if (SUCCEEDED(hr))
                    hr = output_type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
                if (SUCCEEDED(hr) && profile != 0u)
                    hr = output_type->SetUINT32(MF_MT_MPEG2_PROFILE, profile);
                if (SUCCEEDED(hr))
                    hr = set_color_attributes(output_type.Get());
                if (SUCCEEDED(hr))
                    hr = transform_->SetOutputType(output_stream_id_, output_type.Get(), 0);
                if (SUCCEEDED(hr))
                    break;
            }
            if (FAILED(hr))
            {
                error_out = format_hr(L"IMFTransform::SetOutputType(HEVC)", hr);
                return hr;
            }
        }
        else
        {
            constexpr UINT32 profiles[] = { eAVEncH264VProfile_High, eAVEncH264VProfile_Main };
            for (const UINT32 profile : profiles)
            {
                ComPtr<IMFMediaType> output_type;
                if (FAILED(hr = MFCreateMediaType(&output_type)))
                    break;
                hr = output_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                if (SUCCEEDED(hr))
                    hr = output_type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
                if (SUCCEEDED(hr))
                    hr = output_type->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(std::min<uint64_t>(target_bitrate_, 0xFFFFFFFFull)));
                if (SUCCEEDED(hr))
                    hr = MFSetAttributeSize(output_type.Get(), MF_MT_FRAME_SIZE, width_, height_);
                if (SUCCEEDED(hr))
                    hr = MFSetAttributeRatio(output_type.Get(), MF_MT_FRAME_RATE, fps_num_, fps_den_);
                if (SUCCEEDED(hr))
                    hr = MFSetAttributeRatio(output_type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
                if (SUCCEEDED(hr))
                    hr = output_type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
                if (SUCCEEDED(hr))
                    hr = output_type->SetUINT32(MF_MT_MPEG2_PROFILE, profile);
                if (SUCCEEDED(hr))
                    hr = set_color_attributes(output_type.Get());
                if (SUCCEEDED(hr))
                    hr = transform_->SetOutputType(output_stream_id_, output_type.Get(), 0);
                if (SUCCEEDED(hr))
                    break;
            }
            if (FAILED(hr))
            {
                error_out = format_hr(L"IMFTransform::SetOutputType(H264)", hr);
                return hr;
            }
        }

        ComPtr<IMFMediaType> input_type;
        if (FAILED(hr = MFCreateMediaType(&input_type)))
        {
            error_out = format_hr(L"MFCreateMediaType(input)", hr);
            return hr;
        }
        hr = input_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        if (SUCCEEDED(hr))
            hr = input_type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
        if (SUCCEEDED(hr))
            hr = MFSetAttributeSize(input_type.Get(), MF_MT_FRAME_SIZE, width_, height_);
        if (SUCCEEDED(hr))
            hr = MFSetAttributeRatio(input_type.Get(), MF_MT_FRAME_RATE, fps_num_, fps_den_);
        if (SUCCEEDED(hr))
            hr = MFSetAttributeRatio(input_type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        if (SUCCEEDED(hr))
            hr = input_type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        if (SUCCEEDED(hr))
            hr = set_color_attributes(input_type.Get());
        if (SUCCEEDED(hr))
            hr = transform_->SetInputType(input_stream_id_, input_type.Get(), 0);
        if (FAILED(hr))
        {
            error_out = format_hr(L"IMFTransform::SetInputType(NV12)", hr);
            return hr;
        }
        return S_OK;
    }

    HRESULT mf_h264_encoder::create_video_processor(std::wstring& error_out)
    {
        const D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{
            .InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
            .InputFrameRate = { .Numerator = fps_num_, .Denominator = fps_den_ },
            .InputWidth = width_,
            .InputHeight = height_,
            .OutputFrameRate = { .Numerator = fps_num_, .Denominator = fps_den_ },
            .OutputWidth = width_,
            .OutputHeight = height_,
            .Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED
        };
        HRESULT hr = video_device_->CreateVideoProcessorEnumerator(&content, &vp_enum_);
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateVideoProcessorEnumerator", hr);
            return hr;
        }

        UINT bgra_flags = 0;
        UINT nv12_flags = 0;
        if (FAILED(vp_enum_->CheckVideoProcessorFormat(DXGI_FORMAT_B8G8R8A8_UNORM, &bgra_flags))
            || (bgra_flags & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT) == 0
            || FAILED(vp_enum_->CheckVideoProcessorFormat(DXGI_FORMAT_NV12, &nv12_flags))
            || (nv12_flags & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT) == 0)
        {
            error_out = L"D3D11 VideoProcessor BGRA8->NV12 conversion is not supported";
            return E_NOTIMPL;
        }

        if (FAILED(hr = video_device_->CreateVideoProcessor(vp_enum_.Get(), 0, &video_processor_)))
        {
            error_out = format_hr(L"CreateVideoProcessor", hr);
            return hr;
        }

        ComPtr<ID3D11VideoContext1> video_context1;
        if (SUCCEEDED(video_context_.As(&video_context1)))
        {
            video_context1->VideoProcessorSetStreamColorSpace1(video_processor_.Get(), 0, DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
            video_context1->VideoProcessorSetOutputColorSpace1(video_processor_.Get(), DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709);
        }
        else
        {
            D3D11_VIDEO_PROCESSOR_COLOR_SPACE input_cs{};
            input_cs.RGB_Range = 0;
            input_cs.YCbCr_Matrix = 1;
            D3D11_VIDEO_PROCESSOR_COLOR_SPACE output_cs{};
            output_cs.RGB_Range = 0;
            output_cs.YCbCr_Matrix = 1;
            output_cs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
            video_context_->VideoProcessorSetStreamColorSpace(video_processor_.Get(), 0, &input_cs);
            video_context_->VideoProcessorSetOutputColorSpace(video_processor_.Get(), &output_cs);
        }
        video_context_->VideoProcessorSetStreamFrameFormat(video_processor_.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        video_context_->VideoProcessorSetStreamAutoProcessingMode(video_processor_.Get(), 0, FALSE);

        const D3D11_TEXTURE2D_DESC shared_desc{
            .Width = width_,
            .Height = height_,
            .MipLevels = 1,
            .ArraySize = 1,
            .Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            .SampleDesc = { .Count = 1, .Quality = 0 },
            .Usage = D3D11_USAGE_DEFAULT,
            .BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,
            .CPUAccessFlags = 0,
            .MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX | D3D11_RESOURCE_MISC_SHARED_NTHANDLE
        };
        if (FAILED(hr = device_->CreateTexture2D(&shared_desc, nullptr, &shared_bgra_)))
        {
            error_out = format_hr(L"CreateTexture2D(shared BGRA)", hr);
            return hr;
        }
        if (FAILED(hr = shared_bgra_.As(&shared_mutex_)))
        {
            error_out = format_hr(L"QueryInterface(IDXGIKeyedMutex)", hr);
            return hr;
        }
        ComPtr<IDXGIResource1> shared_resource;
        if (FAILED(hr = shared_bgra_.As(&shared_resource))
            || FAILED(hr = shared_resource->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &shared_handle_)))
        {
            error_out = format_hr(L"IDXGIResource1::CreateSharedHandle", hr);
            return hr;
        }

        D3D11_TEXTURE2D_DESC upload_desc = shared_desc;
        upload_desc.MiscFlags = 0;
        if (FAILED(hr = device_->CreateTexture2D(&upload_desc, nullptr, &upload_bgra_)))
        {
            error_out = format_hr(L"CreateTexture2D(upload BGRA)", hr);
            return hr;
        }

        const D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC input_view_desc{
            .FourCC = 0,
            .ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D,
            .Texture2D = { .MipSlice = 0, .ArraySlice = 0 }
        };
        if (FAILED(hr = video_device_->CreateVideoProcessorInputView(shared_bgra_.Get(), vp_enum_.Get(), &input_view_desc, &shared_view_))
            || FAILED(hr = video_device_->CreateVideoProcessorInputView(upload_bgra_.Get(), vp_enum_.Get(), &input_view_desc, &upload_view_)))
        {
            error_out = format_hr(L"CreateVideoProcessorInputView", hr);
            return hr;
        }
        return S_OK;
    }

    HRESULT mf_h264_encoder::capture_parameter_sets(std::wstring& error_out)
    {
        ComPtr<ID3D11RenderTargetView> rtv;
        HRESULT hr = device_->CreateRenderTargetView(upload_bgra_.Get(), nullptr, &rtv);
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateRenderTargetView(upload)", hr);
            return hr;
        }
        constexpr float black[4] = { 0.0f, 0.0f, 0.0f, 1.0f };
        context_->ClearRenderTargetView(rtv.Get(), black);

        capturing_headers_ = true;
        for (int pass = 0; pass < 2; ++pass)
        {
            uint32_t index = 0;
            if (FAILED(hr = acquire_surface(index, error_out)))
                return hr;
            if (FAILED(hr = convert(upload_view_.Get(), index, error_out)))
                return hr;
            force_next_idr_ = true;
            if (FAILED(hr = submit(index, true, error_out)))
                return hr;
            if (FAILED(hr = drain(error_out)))
                return hr;
        }
        capturing_headers_ = false;
        last_surface_ = -1;
        force_next_idr_ = true;

        if (sps_pps_.size() < 12)
        {
            error_out = L"Hardware H.264 encoder MFT did not emit SPS/PPS";
            return MF_E_INVALIDMEDIATYPE;
        }
        return S_OK;
    }

    HRESULT mf_h264_encoder::bind_source_device(ID3D11Device* device, std::wstring& error_out)
    {
        if (source_device_.Get() == device)
            return S_OK;

        LUID luid{};
        std::wstring name;
        HRESULT hr = adapter_luid_of(device, luid, name, error_out);
        if (FAILED(hr))
            return hr;
        if (!same_luid(luid, adapter_luid_))
        {
            error_out = L"D3D11 texture adapter does not match the hardware encoder adapter";
            return E_INVALIDARG;
        }

        ComPtr<ID3D11Device1> device1;
        if (FAILED(hr = device->QueryInterface(IID_PPV_ARGS(&device1))))
        {
            error_out = format_hr(L"QueryInterface(ID3D11Device1)", hr);
            return hr;
        }

        ComPtr<ID3D11Texture2D> opened;
        if (FAILED(hr = device1->OpenSharedResource1(shared_handle_, IID_PPV_ARGS(&opened))))
        {
            error_out = format_hr(L"ID3D11Device1::OpenSharedResource1", hr);
            return hr;
        }
        ComPtr<IDXGIKeyedMutex> mutex;
        if (FAILED(hr = opened.As(&mutex)))
        {
            error_out = format_hr(L"QueryInterface(IDXGIKeyedMutex, source)", hr);
            return hr;
        }

        ComPtr<ID3D11DeviceContext> ctx;
        device->GetImmediateContext(&ctx);
        source_device_ = device;
        source_context_ = std::move(ctx);
        source_shared_bgra_ = std::move(opened);
        source_mutex_ = std::move(mutex);
        return S_OK;
    }

    HRESULT mf_h264_encoder::acquire_surface(uint32_t& index, std::wstring& error_out)
    {
        if (const HRESULT hr = poll_events(error_out); FAILED(hr))
            return hr;

        for (uint32_t i = 0; i < surfaces_.size(); ++i)
        {
            if (surfaces_[i].last_submission <= completed_)
            {
                index = i;
                return S_OK;
            }
        }

        const ULONGLONG deadline = GetTickCount64() + k_event_timeout_ms;
        while (surfaces_.size() >= k_max_surfaces)
        {
            const ULONGLONG now = GetTickCount64();
            if (now >= deadline)
            {
                error_out = need_input_ > 0
                    ? L"Hardware H.264 encoder MFT holds too many input surfaces"
                    : L"Timed out waiting for the hardware H.264 encoder MFT to release an input surface";
                return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
            }

            bool got = false;
            const DWORD remaining = static_cast<DWORD>(deadline - now);
            if (const HRESULT hr = next_event(remaining, got, error_out); FAILED(hr))
                return hr;
            if (!got)
            {
                error_out = need_input_ > 0
                    ? L"Hardware H.264 encoder MFT holds too many input surfaces"
                    : L"Timed out waiting for the hardware H.264 encoder MFT to release an input surface";
                return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
            }
            for (uint32_t i = 0; i < surfaces_.size(); ++i)
            {
                if (surfaces_[i].last_submission <= completed_)
                {
                    index = i;
                    return S_OK;
                }
            }
        }

        const D3D11_TEXTURE2D_DESC desc{
            .Width = width_,
            .Height = height_,
            .MipLevels = 1,
            .ArraySize = 1,
            .Format = DXGI_FORMAT_NV12,
            .SampleDesc = { .Count = 1, .Quality = 0 },
            .Usage = D3D11_USAGE_DEFAULT,
            .BindFlags = D3D11_BIND_RENDER_TARGET,
            .CPUAccessFlags = 0,
            .MiscFlags = 0
        };
        input_surface surface;
        HRESULT hr = device_->CreateTexture2D(&desc, nullptr, &surface.nv12);
        if (FAILED(hr))
        {
            error_out = format_hr(L"CreateTexture2D(NV12)", hr);
            return hr;
        }

        const D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC view_desc{
            .ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D,
            .Texture2D = { .MipSlice = 0 }
        };
        if (FAILED(hr = video_device_->CreateVideoProcessorOutputView(surface.nv12.Get(), vp_enum_.Get(), &view_desc, &surface.view)))
        {
            error_out = format_hr(L"CreateVideoProcessorOutputView", hr);
            return hr;
        }

        surfaces_.push_back(std::move(surface));
        index = static_cast<uint32_t>(surfaces_.size() - 1);
        return S_OK;
    }

    HRESULT mf_h264_encoder::convert(ID3D11VideoProcessorInputView* input, const uint32_t surface_index, std::wstring& error_out)
    {
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = input;
        const HRESULT hr = video_context_->VideoProcessorBlt(video_processor_.Get(), surfaces_[surface_index].view.Get(), 0, 1, &stream);
        if (FAILED(hr))
            error_out = format_hr(L"VideoProcessorBlt", hr);
        return hr;
    }

    HRESULT mf_h264_encoder::encode_dx11_texture(ID3D11Texture2D* texture, const bool reuse_previous_input, std::wstring& error_out)
    {
        if (finalized_ || !transform_)
            return E_UNEXPECTED;
        if (reuse_previous_input && last_surface_ >= 0)
            return submit(static_cast<uint32_t>(last_surface_), false, error_out);
        if (!texture)
            return E_INVALIDARG;

        D3D11_TEXTURE2D_DESC desc{};
        texture->GetDesc(&desc);
        if (desc.Width != width_ || desc.Height != height_ || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM || desc.SampleDesc.Count != 1)
        {
            error_out = L"Input D3D11 texture dimensions or format do not match encoder configuration";
            return E_INVALIDARG;
        }

        ComPtr<ID3D11Device> source;
        texture->GetDevice(&source);
        HRESULT hr = bind_source_device(source.Get(), error_out);
        if (FAILED(hr))
            return hr;

        uint32_t index = 0;
        if (FAILED(hr = acquire_surface(index, error_out)))
            return hr;

        if (FAILED(hr = source_mutex_->AcquireSync(0, INFINITE)))
        {
            error_out = format_hr(L"IDXGIKeyedMutex::AcquireSync(source)", hr);
            return hr;
        }
        source_context_->CopySubresourceRegion(source_shared_bgra_.Get(), 0, 0, 0, 0, texture, 0, nullptr);
        if (FAILED(hr = source_mutex_->ReleaseSync(1)))
        {
            error_out = format_hr(L"IDXGIKeyedMutex::ReleaseSync(source)", hr);
            return hr;
        }

        if (FAILED(hr = shared_mutex_->AcquireSync(1, INFINITE)))
        {
            error_out = format_hr(L"IDXGIKeyedMutex::AcquireSync(encoder)", hr);
            return hr;
        }
        const HRESULT convert_hr = convert(shared_view_.Get(), index, error_out);
        hr = shared_mutex_->ReleaseSync(0);
        if (FAILED(convert_hr))
            return convert_hr;
        if (FAILED(hr))
        {
            error_out = format_hr(L"IDXGIKeyedMutex::ReleaseSync(encoder)", hr);
            return hr;
        }

        return submit(index, false, error_out);
    }

    HRESULT mf_h264_encoder::encode_bgra_buffer(const uint8_t* bgra_data, const uint32_t stride, const bool reuse_previous_input, std::wstring& error_out)
    {
        if (finalized_ || !transform_)
            return E_UNEXPECTED;
        if (reuse_previous_input && last_surface_ >= 0)
            return submit(static_cast<uint32_t>(last_surface_), false, error_out);
        if (!bgra_data)
            return E_INVALIDARG;
        if (stride < width_ * 4u)
        {
            error_out = L"BGRA buffer stride is smaller than frame width * 4";
            return E_INVALIDARG;
        }

        uint32_t index = 0;
        HRESULT hr = acquire_surface(index, error_out);
        if (FAILED(hr))
            return hr;

        context_->UpdateSubresource(upload_bgra_.Get(), 0, nullptr, bgra_data, stride, 0);
        if (FAILED(hr = convert(upload_view_.Get(), index, error_out)))
            return hr;
        return submit(index, false, error_out);
    }

    HRESULT mf_h264_encoder::submit(const uint32_t surface_index, const bool dummy, std::wstring& error_out)
    {
        HRESULT hr = wait_for_input_request(error_out);
        if (FAILED(hr))
            return hr;

        const bool expect_idr = force_next_idr_;
        if (expect_idr)
        {
            hr = set_codec_value(codec_api_.Get(), CODECAPI_AVEncVideoForceKeyFrame, VT_UI4, 1);
            if (FAILED(hr) && !dummy)
            {
                error_out = format_hr(L"ICodecAPI::SetValue(AVEncVideoForceKeyFrame)", hr);
                return hr;
            }
            force_next_idr_ = false;
        }

        ComPtr<IMFMediaBuffer> buffer;
        if (FAILED(hr = MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), surfaces_[surface_index].nv12.Get(), 0, FALSE, &buffer)))
        {
            error_out = format_hr(L"MFCreateDXGISurfaceBuffer", hr);
            return hr;
        }
        ComPtr<IMF2DBuffer> buffer2d;
        DWORD length = 0;
        if (SUCCEEDED(buffer.As(&buffer2d)) && SUCCEEDED(buffer2d->GetContiguousLength(&length)))
            buffer->SetCurrentLength(length);

        ComPtr<IMFSample> sample;
        if (FAILED(hr = MFCreateSample(&sample)) || FAILED(hr = sample->AddBuffer(buffer.Get())))
        {
            error_out = format_hr(L"MFCreateSample(input)", hr);
            return hr;
        }
        const uint64_t time = mul_div_64(sample_counter_, 10000000ull * fps_den_, fps_num_);
        const uint64_t next_time = mul_div_64(sample_counter_ + 1, 10000000ull * fps_den_, fps_num_);
        sample->SetSampleTime(static_cast<LONGLONG>(time));
        sample->SetSampleDuration(static_cast<LONGLONG>(next_time - time));

        pending_.push_back(pending_frame{ .frame_index = current_frame_index_, .expect_idr = expect_idr, .dummy = dummy });
        hr = transform_->ProcessInput(input_stream_id_, sample.Get(), 0);
        if (hr == MF_E_NOTACCEPTING)
        {
            need_input_ = 0;
            restarted_ = false;
            if (SUCCEEDED(hr = wait_for_input_request(error_out)))
                hr = transform_->ProcessInput(input_stream_id_, sample.Get(), 0);
        }
        if (FAILED(hr))
        {
            pending_.pop_back();
            if (error_out.empty())
                error_out = format_hr(L"IMFTransform::ProcessInput", hr);
            return hr;
        }

        --need_input_;
        ++submitted_;
        ++sample_counter_;
        surfaces_[surface_index].last_submission = submitted_;
        last_surface_ = static_cast<int32_t>(surface_index);
        if (!dummy)
            ++current_frame_index_;
        return poll_events(error_out);
    }

    HRESULT mf_h264_encoder::wait_for_input_request(std::wstring& error_out)
    {
        while (need_input_ == 0)
        {
            bool got = false;
            if (const HRESULT hr = next_event(restarted_ ? k_restart_timeout_ms : k_event_timeout_ms, got, error_out); FAILED(hr))
                return hr;
            if (got)
                continue;
            if (restarted_)
            {
                need_input_ = 1;
                break;
            }
            error_out = L"Timed out waiting for the hardware H.264 encoder MFT to request input";
            return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        }
        restarted_ = false;
        return S_OK;
    }

    HRESULT mf_h264_encoder::next_event(const DWORD timeout_ms, bool& got_event, std::wstring& error_out)
    {
        ComPtr<IMFMediaEvent> event;
        const HRESULT hr = waiter_->wait(timeout_ms, event, got_event);
        if (FAILED(hr))
        {
            error_out = format_hr(L"IMFMediaEventGenerator::GetEvent", hr);
            return hr;
        }
        if (!got_event)
            return S_OK;

        MediaEventType type = MEUnknown;
        HRESULT status = S_OK;
        event->GetType(&type);
        event->GetStatus(&status);
        if (FAILED(status))
        {
            error_out = std::format(L"Hardware H.264 encoder MFT reported event {} with status 0x{:08X}", static_cast<unsigned int>(type), static_cast<unsigned int>(status));
            return status;
        }

        switch (type)
        {
        case METransformNeedInput:
            ++need_input_;
            return S_OK;
        case METransformHaveOutput:
            return process_output(error_out);
        case METransformDrainComplete:
            drain_complete_ = true;
            return S_OK;
        case MEError:
            error_out = L"Hardware H.264 encoder MFT reported MEError";
            return E_FAIL;
        default:
            return S_OK;
        }
    }

    HRESULT mf_h264_encoder::poll_events(std::wstring& error_out)
    {
        while (true)
        {
            bool got = false;
            if (const HRESULT hr = next_event(0, got, error_out); FAILED(hr))
                return hr;
            if (!got)
                return S_OK;
        }
    }

    HRESULT mf_h264_encoder::drain(std::wstring& error_out)
    {
        if (pending_.empty())
            return S_OK;

        drain_complete_ = false;
        HRESULT hr = transform_->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0);
        if (FAILED(hr))
        {
            error_out = format_hr(L"ProcessMessage(COMMAND_DRAIN)", hr);
            return hr;
        }
        while (!drain_complete_)
        {
            bool got = false;
            if (FAILED(hr = next_event(k_event_timeout_ms, got, error_out)))
                return hr;
            if (!got)
            {
                error_out = L"Timed out waiting for the hardware H.264 encoder MFT to drain";
                return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
            }
        }

        if (!pending_.empty())
        {
            error_out = std::format(L"Hardware H.264 encoder MFT dropped {} frame(s)", pending_.size());
            return E_FAIL;
        }

        need_input_ = 0;
        restarted_ = true;
        if (FAILED(hr = transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0)))
        {
            error_out = format_hr(L"ProcessMessage(NOTIFY_START_OF_STREAM, after drain)", hr);
            return hr;
        }
        return S_OK;
    }

    HRESULT mf_h264_encoder::process_output(std::wstring& error_out)
    {
        MFT_OUTPUT_STREAM_INFO info{};
        HRESULT hr = transform_->GetOutputStreamInfo(output_stream_id_, &info);
        if (FAILED(hr))
        {
            error_out = format_hr(L"IMFTransform::GetOutputStreamInfo", hr);
            return hr;
        }

        ComPtr<IMFSample> own_sample;
        const bool mft_provides = (info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
        if (!mft_provides)
        {
            ComPtr<IMFMediaBuffer> buffer;
            const DWORD size = std::max<DWORD>(info.cbSize, width_ * height_ * 2u);
            if (FAILED(hr = MFCreateMemoryBuffer(size, &buffer)) || FAILED(hr = MFCreateSample(&own_sample)) || FAILED(hr = own_sample->AddBuffer(buffer.Get())))
            {
                error_out = format_hr(L"MFCreateSample(output)", hr);
                return hr;
            }
        }

        MFT_OUTPUT_DATA_BUFFER output{};
        output.dwStreamID = output_stream_id_;
        output.pSample = own_sample.Get();
        DWORD status = 0;
        hr = transform_->ProcessOutput(0, 1, &output, &status);
        if (output.pEvents)
            output.pEvents->Release();

        ComPtr<IMFSample> sample;
        if (mft_provides)
            sample.Attach(output.pSample);
        else
            sample = own_sample;

        if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
        {
            ComPtr<IMFMediaType> new_type;
            if (FAILED(hr = transform_->GetOutputAvailableType(output_stream_id_, 0, &new_type))
                || FAILED(hr = transform_->SetOutputType(output_stream_id_, new_type.Get(), 0)))
            {
                error_out = format_hr(L"IMFTransform::SetOutputType(stream change)", hr);
                return hr;
            }
            return S_OK;
        }
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
            return S_OK;
        if (FAILED(hr))
        {
            error_out = format_hr(L"IMFTransform::ProcessOutput", hr);
            return hr;
        }
        if (!sample)
            return S_OK;

        ComPtr<IMFMediaBuffer> contiguous;
        if (FAILED(hr = sample->ConvertToContiguousBuffer(&contiguous)))
        {
            error_out = format_hr(L"IMFSample::ConvertToContiguousBuffer", hr);
            return hr;
        }
        BYTE* data = nullptr;
        DWORD length = 0;
        if (FAILED(hr = contiguous->Lock(&data, nullptr, &length)))
        {
            error_out = format_hr(L"IMFMediaBuffer::Lock(output)", hr);
            return hr;
        }
        hr = deliver(data, length, error_out);
        contiguous->Unlock();
        return hr;
    }

    HRESULT mf_h264_encoder::deliver(const uint8_t* data, const size_t size, std::wstring& error_out)
    {
        if (pending_.empty())
        {
            error_out = L"Hardware H.264 encoder MFT emitted more frames than it received";
            return E_UNEXPECTED;
        }
        const pending_frame frame = pending_.front();
        pending_.pop_front();
        ++completed_;

        packet_scratch_.clear();
        header_scratch_.clear();
        bool is_idr = false;
        bool has_header = false;
        uint32_t parsed_profile = profile_idc_;
        uint32_t parsed_level = level_idc_;

        if (is_hevc_)
        {
            nal_unit vps_nal{};
            nal_unit sps_nal{};
            nal_unit pps_nal{};
            for_each_nal(data, size, true, [&](const nal_unit& nal) {
                switch (nal.type)
                {
                case 19:
                case 20:
                case 21:
                    is_idr = true;
                    append_nal(packet_scratch_, nal);
                    break;
                case 32:
                    if (!vps_nal.data)
                        vps_nal = nal;
                    break;
                case 33:
                    if (!sps_nal.data)
                    {
                        sps_nal = nal;
                        parse_hevc_sps_profile_level(nal.data, nal.size, parsed_profile, parsed_level);
                    }
                    break;
                case 34:
                    if (!pps_nal.data)
                        pps_nal = nal;
                    break;
                case 35:
                    break;
                default:
                    append_nal(packet_scratch_, nal);
                    break;
                }
            });

            if (vps_nal.data && sps_nal.data && pps_nal.data)
            {
                append_nal(header_scratch_, vps_nal);
                append_nal(header_scratch_, sps_nal);
                append_nal(header_scratch_, pps_nal);
                has_header = true;
            }
        }
        else
        {
            bool has_sps = false;
            bool has_pps = false;
            for_each_nal(data, size, false, [&](const nal_unit& nal) {
                switch (nal.type)
                {
                case 5:
                    is_idr = true;
                    append_nal(packet_scratch_, nal);
                    break;
                case 7:
                    if (!has_sps)
                    {
                        has_sps = true;
                        append_nal(header_scratch_, nal);
                    }
                    break;
                case 8:
                    if (has_sps && !has_pps)
                    {
                        has_pps = true;
                        append_nal(header_scratch_, nal);
                    }
                    break;
                case 9:
                    break;
                default:
                    append_nal(packet_scratch_, nal);
                    break;
                }
            });
            has_header = has_sps && has_pps;
            if (has_header && header_scratch_.size() > 8)
            {
                parsed_profile = header_scratch_[5];
                parsed_level = header_scratch_[7];
            }
        }

        if (frame.expect_idr && !is_idr)
        {
            error_out = is_hevc_
                ? L"Hardware HEVC encoder MFT did not emit an IDR frame at a chunk start"
                : L"Hardware H.264 encoder MFT did not emit an IDR frame at a chunk start";
            return E_FAIL;
        }

        if (has_header)
        {
            if (sps_pps_.empty())
            {
                sps_pps_ = header_scratch_;
                profile_idc_ = parsed_profile;
                level_idc_ = parsed_level;
            }
            else if (sps_pps_ != header_scratch_)
            {
                error_out = is_hevc_
                    ? L"Hardware HEVC encoder MFT changed VPS/SPS/PPS mid-stream"
                    : L"Hardware H.264 encoder MFT changed SPS/PPS mid-stream";
                return E_FAIL;
            }
        }

        if (frame.dummy || capturing_headers_)
            return S_OK;
        if (packet_scratch_.empty())
        {
            error_out = L"Hardware H.264 encoder MFT emitted an empty frame";
            return E_FAIL;
        }

        if (packet_callback_)
        {
            packet_callback_(packet_user_data_, frame.frame_index, is_idr ? 1 : 0, packet_scratch_.data(), static_cast<uint32_t>(packet_scratch_.size()));
            return S_OK;
        }
        return muxer_.write_video_frame(packet_scratch_.data(), packet_scratch_.size(), frame.frame_index, is_idr, error_out);
    }

    HRESULT mf_h264_encoder::begin_chunk(const uint64_t start_frame_index, uint32_t, std::wstring& error_out)
    {
        if (finalized_ || !transform_)
            return E_UNEXPECTED;
        if (const HRESULT hr = flush_chunk(error_out); FAILED(hr))
            return hr;

        current_frame_index_ = start_frame_index;
        force_next_idr_ = true;
        last_surface_ = -1;
        return S_OK;
    }

    HRESULT mf_h264_encoder::flush_chunk(std::wstring& error_out)
    {
        if (!transform_)
            return S_OK;
        return drain(error_out);
    }

    HRESULT mf_h264_encoder::write_audio_float(const float* samples, const uint32_t sample_count, std::wstring& error_out)
    {
        return muxer_.write_audio_float(samples, sample_count, error_out);
    }

    HRESULT mf_h264_encoder::write_audio_aac(const uint8_t* data, const uint32_t size, const uint32_t sample_frames, std::wstring& error_out)
    {
        return muxer_.write_audio_aac(data, size, sample_frames, error_out);
    }

    HRESULT mf_h264_encoder::finalize(std::wstring& error_out)
    {
        if (finalized_)
            return S_OK;

        HRESULT hr = flush_chunk(error_out);
        finalized_ = true;
        if (streaming_)
        {
            transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            streaming_ = false;
        }
        if (muxer_ready_)
        {
            std::wstring mux_error;
            const HRESULT mux_hr = muxer_.finalize(mux_error);
            if (SUCCEEDED(hr) && FAILED(mux_hr))
            {
                hr = mux_hr;
                error_out = mux_error;
            }
        }
        return hr;
    }

    void mf_h264_encoder::cleanup() noexcept
    {
        if (transform_ && streaming_)
        {
            transform_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            streaming_ = false;
        }
        if (transform_)
        {
            ComPtr<IMFShutdown> shutdown;
            if (SUCCEEDED(transform_.As(&shutdown)))
                shutdown->Shutdown();
        }
        if (activate_)
            activate_->ShutdownObject();

        surfaces_.clear();
        pending_.clear();
        source_mutex_.Reset();
        source_shared_bgra_.Reset();
        source_context_.Reset();
        source_device_.Reset();
        upload_view_.Reset();
        upload_bgra_.Reset();
        shared_view_.Reset();
        shared_mutex_.Reset();
        shared_bgra_.Reset();
        video_processor_.Reset();
        vp_enum_.Reset();
        codec_api_.Reset();
        if (waiter_)
            waiter_->detach();
        waiter_.Reset();
        events_.Reset();
        transform_.Reset();
        activate_.Reset();
        device_manager_.Reset();
        video_context_.Reset();
        video_device_.Reset();
        context_.Reset();
        device_.Reset();
        if (shared_handle_)
        {
            CloseHandle(shared_handle_);
            shared_handle_ = nullptr;
        }
        if (mf_started_)
        {
            MFShutdown();
            mf_started_ = false;
        }
    }
}
