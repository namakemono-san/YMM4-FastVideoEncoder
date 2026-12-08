#include "hevc_headers.h"

#include <algorithm>

namespace fve
{
    namespace
    {
        class bit_writer
        {
        public:
            void write_bits(const uint32_t value, const int count)
            {
                for (int i = count - 1; i >= 0; --i)
                    write_bit((value >> i) & 1u);
            }

            void write_bit(const uint32_t bit)
            {
                current_byte_ = ((current_byte_ << 1) | (bit & 1u)) & 0xFFu;
                ++bit_count_;
                if (bit_count_ == 8)
                {
                    bytes_.push_back(static_cast<uint8_t>(current_byte_));
                    current_byte_ = 0;
                    bit_count_ = 0;
                }
            }

            void write_ue(const uint32_t value)
            {
                const uint32_t code = value + 1u;
                int bits = 0;
                for (uint32_t tmp = code; tmp > 0; tmp >>= 1)
                    ++bits;

                for (int i = 0; i < bits - 1; ++i)
                    write_bit(0);

                write_bits(code, bits);
            }

            void write_se(const int32_t value)
            {
                const uint32_t mapped = value <= 0
                    ? static_cast<uint32_t>(-2 * value)
                    : static_cast<uint32_t>(2 * value - 1);
                write_ue(mapped);
            }

            void write_rbsp_trailing_bits()
            {
                write_bit(1);
                while (bit_count_ != 0)
                    write_bit(0);
            }

            [[nodiscard]] const std::vector<uint8_t>& bytes() const noexcept
            {
                return bytes_;
            }

        private:
            std::vector<uint8_t> bytes_;
            uint32_t bit_count_ = 0;
            uint32_t current_byte_ = 0;
        };

        void append_annex_b_hevc_nal(std::vector<uint8_t>& out, const uint8_t nal_type, const std::vector<uint8_t>& rbsp)
        {
            out.push_back(0x00);
            out.push_back(0x00);
            out.push_back(0x00);
            out.push_back(0x01);
            out.push_back(static_cast<uint8_t>((nal_type & 0x3Fu) << 1));
            out.push_back(0x01);

            int zero_count = 0;
            for (const uint8_t b : rbsp)
            {
                if (zero_count == 2 && b <= 0x03)
                {
                    out.push_back(0x03);
                    zero_count = 0;
                }

                out.push_back(b);
                if (b == 0x00)
                    ++zero_count;
                else
                    zero_count = 0;
            }
        }

        void write_profile_tier_level(bit_writer& w, const hevc_header_params& p)
        {
            const uint32_t profile_idc = p.profile_idc > 0 ? (p.profile_idc & 0x1Fu) : 1u;
            const uint32_t tier_flag = p.tier_flag != 0 ? 1u : 0u;
            const uint32_t compat_flags = profile_idc < 32u ? (1u << (31u - profile_idc)) : 0u;

            w.write_bits(0, 2);
            w.write_bit(tier_flag);
            w.write_bits(profile_idc, 5);
            w.write_bits(compat_flags, 32);
            w.write_bit(1);
            w.write_bit(0);
            w.write_bit(1);
            w.write_bit(1);
            w.write_bits(0, 12);
            w.write_bits(0, 32);
            w.write_bits(p.level_idc & 0xFFu, 8);
        }

        std::vector<uint8_t> build_vps_rbsp(const hevc_header_params& p)
        {
            bit_writer w;
            w.write_bits(0, 4);
            w.write_bit(1);
            w.write_bit(1);
            w.write_bits(0, 6);
            w.write_bits(0, 3);
            w.write_bit(1);
            w.write_bits(0xFFFFu, 16);

            write_profile_tier_level(w, p);

            w.write_bit(0);
            w.write_ue(1);
            w.write_ue(0);
            w.write_ue(0);

            w.write_bits(0, 6);
            w.write_ue(0);
            w.write_bit(0);
            w.write_bit(0);

            w.write_rbsp_trailing_bits();
            return w.bytes();
        }

        std::vector<uint8_t> build_sps_rbsp(const hevc_header_params& p)
        {
            const uint32_t min_cu_enum = std::min(p.min_cu_size_enum, 3u);
            const uint32_t max_cu_enum = std::clamp(p.max_cu_size_enum, min_cu_enum, 3u);
            const uint32_t min_tu_enum = std::min(p.min_tu_size_enum, 3u);
            const uint32_t max_tu_enum = std::clamp(p.max_tu_size_enum, min_tu_enum, 3u);
            const uint32_t min_cb_size = 1u << (min_cu_enum + 3u);
            const uint32_t coded_w = std::max(p.encoded_width, p.width);
            const uint32_t coded_h = std::max(p.encoded_height, p.height);
            const uint32_t pic_w = (coded_w + min_cb_size - 1u) & ~(min_cb_size - 1u);
            const uint32_t pic_h = (coded_h + min_cb_size - 1u) & ~(min_cb_size - 1u);

            bit_writer w;
            w.write_bits(0, 4);
            w.write_bits(0, 3);
            w.write_bit(1);

            write_profile_tier_level(w, p);

            w.write_ue(0);
            w.write_ue(1);
            w.write_ue(pic_w);
            w.write_ue(pic_h);

            const uint32_t crop_right = pic_w > p.width ? (pic_w - p.width) / 2u : 0u;
            const uint32_t crop_bottom = pic_h > p.height ? (pic_h - p.height) / 2u : 0u;
            if (crop_right > 0 || crop_bottom > 0)
            {
                w.write_bit(1);
                w.write_ue(0);
                w.write_ue(crop_right);
                w.write_ue(0);
                w.write_ue(crop_bottom);
            }
            else
            {
                w.write_bit(0);
            }

            w.write_ue(0);
            w.write_ue(0);
            w.write_ue(p.log2_max_pic_order_cnt_lsb_minus4);

            w.write_bit(0);
            w.write_ue(1);
            w.write_ue(0);
            w.write_ue(0);

            w.write_ue(min_cu_enum);
            w.write_ue(max_cu_enum - min_cu_enum);
            w.write_ue(min_tu_enum);
            w.write_ue(max_tu_enum - min_tu_enum);
            w.write_ue(p.max_transform_hierarchy_depth_inter);
            w.write_ue(p.max_transform_hierarchy_depth_intra);

            w.write_bit(0);
            w.write_bit(p.amp_enabled ? 1u : 0u);
            w.write_bit(p.sao_enabled ? 1u : 0u);
            w.write_bit(0);

            w.write_ue(0);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(p.strong_intra_smoothing_enabled ? 1u : 0u);

            w.write_bit(1);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(1);
            w.write_bits(5, 3);
            w.write_bit(0);
            w.write_bit(1);
            w.write_bits(1, 8);
            w.write_bits(1, 8);
            w.write_bits(1, 8);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(0);

            if (p.fps_num > 0 && p.fps_den > 0)
            {
                w.write_bit(1);
                w.write_bits(p.fps_den, 32);
                w.write_bits(p.fps_num, 32);
                w.write_bit(0);
                w.write_bit(0);
            }
            else
            {
                w.write_bit(0);
            }

            w.write_bit(0);
            w.write_bit(0);

            w.write_rbsp_trailing_bits();
            return w.bytes();
        }

        std::vector<uint8_t> build_pps_rbsp(const hevc_header_params& p)
        {
            bit_writer w;
            w.write_ue(0);
            w.write_ue(0);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bits(0, 3);
            w.write_bit(0);
            w.write_bit(1);
            w.write_ue(0);
            w.write_ue(0);
            w.write_se(0);
            w.write_bit(p.constrained_intra_pred ? 1u : 0u);
            w.write_bit(p.transform_skip_enabled ? 1u : 0u);
            if (p.cu_qp_delta_enabled)
            {
                w.write_bit(1);
                w.write_ue(0);
            }
            else
            {
                w.write_bit(0);
            }
            w.write_se(0);
            w.write_se(0);
            w.write_bit(1);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(p.loop_filter_across_slices_disabled ? 0u : 1u);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(0);
            w.write_ue(0);
            w.write_bit(0);
            w.write_bit(0);

            w.write_rbsp_trailing_bits();
            return w.bytes();
        }
    }

    std::vector<uint8_t> build_hevc_vps_sps_pps_annex_b(const hevc_header_params& params)
    {
        if (params.width == 0 || params.height == 0)
            return {};

        std::vector<uint8_t> result;
        append_annex_b_hevc_nal(result, 32, build_vps_rbsp(params));
        append_annex_b_hevc_nal(result, 33, build_sps_rbsp(params));
        append_annex_b_hevc_nal(result, 34, build_pps_rbsp(params));
        return result;
    }
}
