#include "h264_headers.h"

namespace fve
{
    namespace
    {
        class BitWriter
        {
        public:
            void WriteBits(uint32_t value, int count)
            {
                for (int i = count - 1; i >= 0; --i)
                    WriteBit((value >> i) & 1u);
            }

            void WriteBit(uint32_t bit)
            {
                currentByte_ = static_cast<uint8_t>((currentByte_ << 1) | (bit & 1u));
                ++bitCount_;
                if (bitCount_ == 8)
                {
                    bytes_.push_back(currentByte_);
                    currentByte_ = 0;
                    bitCount_ = 0;
                }
            }

            void WriteUE(uint32_t value)
            {
                const uint32_t code = value + 1u;
                int bits = 0;
                for (uint32_t tmp = code; tmp > 0; tmp >>= 1)
                    ++bits;

                for (int i = 0; i < bits - 1; ++i)
                    WriteBit(0);

                WriteBits(code, bits);
            }

            void WriteSE(int32_t value)
            {
                const uint32_t mapped = value <= 0
                    ? static_cast<uint32_t>(-2 * value)
                    : static_cast<uint32_t>(2 * value - 1);
                WriteUE(mapped);
            }

            void WriteRbspTrailingBits()
            {
                WriteBit(1);
                while (bitCount_ != 0)
                    WriteBit(0);
            }

            const std::vector<uint8_t>& Bytes() const noexcept
            {
                return bytes_;
            }

        private:
            std::vector<uint8_t> bytes_;
            uint8_t currentByte_ = 0;
            int bitCount_ = 0;
        };

        void AppendAnnexBNal(std::vector<uint8_t>& out, uint8_t nalHeader, const std::vector<uint8_t>& rbsp)
        {
            out.push_back(0x00);
            out.push_back(0x00);
            out.push_back(0x00);
            out.push_back(0x01);
            out.push_back(nalHeader);

            int zeroCount = 0;
            for (uint8_t b : rbsp)
            {
                if (zeroCount == 2 && b <= 0x03)
                {
                    out.push_back(0x03);
                    zeroCount = 0;
                }

                out.push_back(b);
                if (b == 0x00)
                    ++zeroCount;
                else
                    zeroCount = 0;
            }
        }

        std::vector<uint8_t> BuildSpsRbsp(const H264HeaderParams& p)
        {
            BitWriter w;
            w.WriteBits(p.profileIdc, 8);
            w.WriteBits(0, 8);
            w.WriteBits(p.levelIdc, 8);
            w.WriteUE(0);

            if (p.profileIdc == 100 || p.profileIdc == 110 || p.profileIdc == 122 || p.profileIdc == 244)
            {
                w.WriteUE(1);
                w.WriteUE(0);
                w.WriteUE(0);
                w.WriteBit(0);
                w.WriteBit(0);
            }

            w.WriteUE(p.log2MaxFrameNumMinus4);
            w.WriteUE(0);
            w.WriteUE(p.log2MaxPicOrderCntLsbMinus4);
            w.WriteUE(p.maxNumRefFrames);
            w.WriteBit(0);

            const uint32_t mbWidth = (p.width + 15u) / 16u;
            const uint32_t mbHeight = (p.height + 15u) / 16u;
            w.WriteUE(mbWidth - 1u);
            w.WriteUE(mbHeight - 1u);

            w.WriteBit(1);
            w.WriteBit(1);

            const uint32_t cropRight = (mbWidth * 16u - p.width) / 2u;
            const uint32_t cropBottom = (mbHeight * 16u - p.height) / 2u;
            if (cropRight > 0 || cropBottom > 0)
            {
                w.WriteBit(1);
                w.WriteUE(0);
                w.WriteUE(cropRight);
                w.WriteUE(0);
                w.WriteUE(cropBottom);
            }
            else
            {
                w.WriteBit(0);
            }

            w.WriteBit(1);
            w.WriteBit(0);
            w.WriteBit(0);

            w.WriteBit(1);
            w.WriteBits(5, 3);
            w.WriteBit(0);
            w.WriteBit(1);
            w.WriteBits(1, 8);
            w.WriteBits(1, 8);
            w.WriteBits(1, 8);

            w.WriteBit(0);

            if (p.fpsNum > 0 && p.fpsDen > 0)
            {
                w.WriteBit(1);
                w.WriteBits(p.fpsDen, 32);
                w.WriteBits(p.fpsNum * 2u, 32);
                w.WriteBit(1);
            }
            else
            {
                w.WriteBit(0);
            }

            w.WriteBit(0);
            w.WriteBit(0);
            w.WriteBit(0);
            w.WriteBit(0);

            w.WriteRbspTrailingBits();
            return w.Bytes();
        }

        std::vector<uint8_t> BuildPpsRbsp(const H264HeaderParams& p)
        {
            BitWriter w;
            w.WriteUE(0);
            w.WriteUE(0);
            w.WriteBit(p.cabac ? 1u : 0u);
            w.WriteBit(0);
            w.WriteUE(0);
            w.WriteUE(0);
            w.WriteUE(0);
            w.WriteBit(0);
            w.WriteBits(0, 2);
            w.WriteSE(0);
            w.WriteSE(0);
            w.WriteSE(0);
            w.WriteBit(1);
            w.WriteBit(p.constrainedIntraPred ? 1u : 0u);
            w.WriteBit(0);

            if (p.profileIdc == 100 && p.transform8x8)
            {
                w.WriteBit(1);
                w.WriteBit(0);
                w.WriteSE(0);
            }

            w.WriteRbspTrailingBits();
            return w.Bytes();
        }
    }

    std::vector<uint8_t> BuildH264SpsPpsAnnexB(const H264HeaderParams& params)
    {
        std::vector<uint8_t> result;
        AppendAnnexBNal(result, 0x67, BuildSpsRbsp(params));
        AppendAnnexBNal(result, 0x68, BuildPpsRbsp(params));
        return result;
    }
}
