#pragma once

#include <cstdint>
#include <vector>

namespace fve
{
    struct H264HeaderParams
    {
        uint32_t width;
        uint32_t height;
        uint32_t fpsNum;
        uint32_t fpsDen;
        uint32_t profileIdc;
        uint32_t levelIdc;
        bool cabac;
        bool transform8x8;
        bool constrainedIntraPred;
        uint32_t log2MaxFrameNumMinus4;
        uint32_t log2MaxPicOrderCntLsbMinus4;
        uint32_t maxNumRefFrames;
    };

    std::vector<uint8_t> BuildH264SpsPpsAnnexB(const H264HeaderParams& params);
}
