#include "h264_headers.h"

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

        void append_annex_b_nal(std::vector<uint8_t>& out, const uint8_t nal_header, const std::vector<uint8_t>& rbsp)
        {
            out.push_back(0x00);
            out.push_back(0x00);
            out.push_back(0x00);
            out.push_back(0x01);
            out.push_back(nal_header);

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

        std::vector<uint8_t> build_sps_rbsp(const h264_header_params& p)
        {
            bit_writer w;
            w.write_bits(p.profile_idc, 8);
            w.write_bits(0, 8);
            w.write_bits(p.level_idc, 8);
            w.write_ue(0);

            if (p.profile_idc == 100 || p.profile_idc == 110 || p.profile_idc == 122 || p.profile_idc == 244)
            {
                w.write_ue(1);
                w.write_ue(0);
                w.write_ue(0);
                w.write_bit(0);
                w.write_bit(0);
            }

            w.write_ue(p.log2_max_frame_num_minus4);
            w.write_ue(0);
            w.write_ue(p.log2_max_pic_order_cnt_lsb_minus4);
            w.write_ue(p.max_num_ref_frames);
            w.write_bit(0);

            const uint32_t mb_width = (p.width + 15u) / 16u;
            const uint32_t mb_height = (p.height + 15u) / 16u;
            w.write_ue(mb_width - 1u);
            w.write_ue(mb_height - 1u);

            w.write_bit(1);
            w.write_bit(1);

            const uint32_t crop_right = (mb_width * 16u - p.width) / 2u;
            if (const uint32_t crop_bottom = (mb_height * 16u - p.height) / 2u; crop_right > 0 || crop_bottom > 0)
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

            if (p.fps_num > 0 && p.fps_den > 0)
            {
                w.write_bit(1);
                w.write_bits(p.fps_den, 32);
                w.write_bits(p.fps_num * 2u, 32);
                w.write_bit(1);
            }
            else
            {
                w.write_bit(0);
            }

            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(0);
            w.write_bit(0);

            w.write_rbsp_trailing_bits();
            return w.bytes();
        }

        std::vector<uint8_t> build_pps_rbsp(const h264_header_params& p)
        {
            bit_writer w;
            w.write_ue(0);
            w.write_ue(0);
            w.write_bit(p.cabac ? 1u : 0u);
            w.write_bit(0);
            w.write_ue(0);
            w.write_ue(0);
            w.write_ue(0);
            w.write_bit(0);
            w.write_bits(0, 2);
            w.write_se(0);
            w.write_se(0);
            w.write_se(0);
            w.write_bit(1);
            w.write_bit(p.constrained_intra_pred ? 1u : 0u);
            w.write_bit(0);

            if (p.profile_idc == 100 || p.profile_idc == 110 || p.profile_idc == 122 || p.profile_idc == 244)
            {
                if (p.enable_transform_block)
                {
                    w.write_bit(1);
                    w.write_bit(0);
                    w.write_se(0);
                }
            }

            w.write_rbsp_trailing_bits();
            return w.bytes();
        }
    }

    std::vector<uint8_t> build_h264_sps_pps_annex_b(const h264_header_params& params)
    {
        if (params.width == 0 || params.height == 0)
            return {};

        std::vector<uint8_t> result;
        append_annex_b_nal(result, 0x67, build_sps_rbsp(params));
        append_annex_b_nal(result, 0x68, build_pps_rbsp(params));
        return result;
    }
}
