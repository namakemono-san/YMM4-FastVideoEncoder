#pragma once

#include "encoder_api.h"
#include "mf_muxer.h"
#include "video_encoder.h"

#include <cstdint>
#include <deque>
#include <string>
#include <vector>
#include <wrl/client.h>
#include <wrl/implements.h>
#include <d3d11_4.h>
#include <mfidl.h>
#include <mftransform.h>
#include <strmif.h>

namespace fve
{
    HRESULT probe_mf_h264_support(
        ID3D11Device* dx11_device,
        uint32_t width,
        uint32_t height,
        uint32_t fps_num,
        uint32_t fps_den,
        uint32_t max_sessions,
        fve_mf_probe_result& result,
        std::wstring& error_out);

    HRESULT probe_mf_hevc_support(
        ID3D11Device* dx11_device,
        uint32_t width,
        uint32_t height,
        uint32_t fps_num,
        uint32_t fps_den,
        uint32_t max_sessions,
        fve_mf_probe_result& result,
        std::wstring& error_out);

    uint32_t enum_adapter_names(std::wstring& names_out);

    class mf_event_waiter final
        : public Microsoft::WRL::RuntimeClass<Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>, IMFAsyncCallback>
    {
    public:
        HRESULT RuntimeClassInitialize(IMFMediaEventGenerator* generator)
        {
            generator_ = generator;
            ready_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
            return ready_ ? S_OK : HRESULT_FROM_WIN32(GetLastError());
        }

        ~mf_event_waiter() override
        {
            if (ready_)
                CloseHandle(ready_);
        }

        mf_event_waiter() = default;
        mf_event_waiter(const mf_event_waiter&) = delete;
        mf_event_waiter& operator=(const mf_event_waiter&) = delete;
        mf_event_waiter(mf_event_waiter&&) = delete;
        mf_event_waiter& operator=(mf_event_waiter&&) = delete;

        STDMETHODIMP GetParameters(DWORD*, DWORD*) override
        {
            return E_NOTIMPL;
        }

        STDMETHODIMP Invoke(IMFAsyncResult* result) override
        {
            Microsoft::WRL::ComPtr<IMFMediaEvent> event;
            result_ = generator_->EndGetEvent(result, &event);
            event_ = std::move(event);
            SetEvent(ready_);
            return S_OK;
        }

        HRESULT wait(const DWORD timeout_ms, Microsoft::WRL::ComPtr<IMFMediaEvent>& event_out, bool& got_event)
        {
            got_event = false;
            if (!armed_)
            {
                if (const HRESULT hr = generator_->BeginGetEvent(this, nullptr); FAILED(hr))
                    return hr;
                armed_ = true;
            }

            const DWORD wait_result = WaitForSingleObject(ready_, timeout_ms);
            if (wait_result == WAIT_TIMEOUT)
                return S_OK;
            if (wait_result != WAIT_OBJECT_0)
                return HRESULT_FROM_WIN32(GetLastError());

            armed_ = false;
            got_event = true;
            event_out = std::move(event_);
            return result_;
        }

        void detach() noexcept
        {
            armed_ = false;
        }

    private:
        Microsoft::WRL::ComPtr<IMFMediaEventGenerator> generator_;
        Microsoft::WRL::ComPtr<IMFMediaEvent> event_;
        HANDLE ready_ = nullptr;
        HRESULT result_ = S_OK;
        bool armed_ = false;
    };

    class mf_h264_encoder final : public video_encoder
    {
    public:
        static constexpr uint32_t k_max_surfaces = 32;
        static constexpr DWORD k_event_timeout_ms = 10000;
        static constexpr DWORD k_restart_timeout_ms = 300;

        mf_h264_encoder() = default;
        ~mf_h264_encoder() override;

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

        [[nodiscard]] const std::wstring& adapter_name() const noexcept { return adapter_name_; }
        [[nodiscard]] const std::wstring& encoder_name() const noexcept { return encoder_name_; }

    private:
        struct input_surface
        {
            Microsoft::WRL::ComPtr<ID3D11Texture2D> nv12;
            Microsoft::WRL::ComPtr<ID3D11VideoProcessorOutputView> view;
            uint64_t last_submission = 0;
        };

        struct pending_frame
        {
            uint64_t frame_index = 0;
            bool expect_idr = false;
            bool dummy = false;
            uint8_t reserved[6]{};
        };

        HRESULT initialize_core(const fve_encoder_config& config, std::wstring& error_out);
        HRESULT create_transform(ID3D11Device* source_device, std::wstring& error_out);
        HRESULT create_device(std::wstring& error_out);
        HRESULT configure_codec_api();
        HRESULT set_media_types(std::wstring& error_out);
        HRESULT create_video_processor(std::wstring& error_out);
        HRESULT capture_parameter_sets(std::wstring& error_out);
        HRESULT bind_source_device(ID3D11Device* device, std::wstring& error_out);
        HRESULT acquire_surface(uint32_t& index, std::wstring& error_out);
        HRESULT convert(ID3D11VideoProcessorInputView* input, uint32_t surface_index, std::wstring& error_out);
        HRESULT submit(uint32_t surface_index, bool dummy, std::wstring& error_out);
        HRESULT wait_for_input_request(std::wstring& error_out);
        HRESULT next_event(DWORD timeout_ms, bool& got_event, std::wstring& error_out);
        HRESULT poll_events(std::wstring& error_out);
        HRESULT drain(std::wstring& error_out);
        HRESULT process_output(std::wstring& error_out);
        HRESULT deliver(const uint8_t* data, size_t size, std::wstring& error_out);
        void cleanup() noexcept;

        mf_muxer muxer_;
        std::vector<input_surface> surfaces_;
        std::deque<pending_frame> pending_;
        std::vector<uint8_t> sps_pps_;
        std::vector<uint8_t> packet_scratch_;
        std::vector<uint8_t> header_scratch_;
        std::wstring adapter_name_;
        std::wstring encoder_name_;

        Microsoft::WRL::ComPtr<IMFActivate> activate_;
        Microsoft::WRL::ComPtr<IMFTransform> transform_;
        Microsoft::WRL::ComPtr<IMFMediaEventGenerator> events_;
        Microsoft::WRL::ComPtr<mf_event_waiter> waiter_;
        Microsoft::WRL::ComPtr<ICodecAPI> codec_api_;
        Microsoft::WRL::ComPtr<IMFDXGIDeviceManager> device_manager_;
        Microsoft::WRL::ComPtr<ID3D11Device> device_;
        Microsoft::WRL::ComPtr<ID3D11DeviceContext> context_;
        Microsoft::WRL::ComPtr<ID3D11VideoDevice> video_device_;
        Microsoft::WRL::ComPtr<ID3D11VideoContext> video_context_;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessorEnumerator> vp_enum_;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessor> video_processor_;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> shared_bgra_;
        Microsoft::WRL::ComPtr<IDXGIKeyedMutex> shared_mutex_;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessorInputView> shared_view_;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> upload_bgra_;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessorInputView> upload_view_;
        Microsoft::WRL::ComPtr<ID3D11Device> source_device_;
        Microsoft::WRL::ComPtr<ID3D11DeviceContext> source_context_;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> source_shared_bgra_;
        Microsoft::WRL::ComPtr<IDXGIKeyedMutex> source_mutex_;

        fve_packet_callback packet_callback_ = nullptr;
        void* packet_user_data_ = nullptr;
        HANDLE shared_handle_ = nullptr;
        LUID adapter_luid_{};
        uint64_t target_bitrate_ = 0;
        uint64_t peak_bitrate_ = 0;
        uint64_t submitted_ = 0;
        uint64_t completed_ = 0;
        uint64_t sample_counter_ = 0;
        uint64_t current_frame_index_ = 0;
        uint32_t width_ = 0;
        uint32_t height_ = 0;
        uint32_t fps_num_ = 60;
        uint32_t fps_den_ = 1;
        uint32_t gop_length_ = 120;
        uint32_t qp_ = 20;
        uint32_t rc_mode_ = fve_rc_mode_vbr;
        uint32_t profile_idc_ = 100;
        uint32_t level_idc_ = 42;
        uint32_t need_input_ = 0;
        DWORD input_stream_id_ = 0;
        DWORD output_stream_id_ = 0;
        int32_t last_surface_ = -1;
        bool has_luid_ = false;
        bool mf_started_ = false;
        bool streaming_ = false;
        bool drain_complete_ = false;
        bool restarted_ = false;
        bool force_next_idr_ = true;
        bool capturing_headers_ = false;
        bool finalized_ = false;
        bool muxer_ready_ = false;
        bool is_hevc_ = false;
    };
}
