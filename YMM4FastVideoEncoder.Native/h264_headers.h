#pragma once

#include <cstdint>
#include <vector>

namespace fve
{
    struct h264_header_params
    {
        uint32_t width;
        uint32_t height;
        uint32_t fps_num;
        uint32_t fps_den;
        uint32_t profile_idc;
        uint32_t level_idc;
        uint32_t log2_max_frame_num_minus4;
        uint32_t log2_max_pic_order_cnt_lsb_minus4;
        uint32_t max_num_ref_frames;
        bool cabac;
        bool enable_transform_block;
        bool constrained_intra_pred;
        uint8_t reserved;
    };

    std::vector<uint8_t> build_h264_sps_pps_annex_b(const h264_header_params& params);
}
