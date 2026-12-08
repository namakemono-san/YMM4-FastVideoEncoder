#pragma once

#include <cstdint>
#include <vector>

namespace fve
{
    struct hevc_header_params
    {
        uint32_t width;
        uint32_t height;
        uint32_t encoded_width;
        uint32_t encoded_height;
        uint32_t fps_num;
        uint32_t fps_den;
        uint32_t profile_idc;
        uint32_t tier_flag;
        uint32_t level_idc;
        uint32_t min_cu_size_enum;
        uint32_t max_cu_size_enum;
        uint32_t min_tu_size_enum;
        uint32_t max_tu_size_enum;
        uint32_t max_transform_hierarchy_depth_inter;
        uint32_t max_transform_hierarchy_depth_intra;
        uint32_t log2_max_pic_order_cnt_lsb_minus4;
        bool amp_enabled;
        bool sao_enabled;
        bool transform_skip_enabled;
        bool constrained_intra_pred;
        bool strong_intra_smoothing_enabled;
        bool loop_filter_across_slices_disabled;
        bool cu_qp_delta_enabled;
        uint8_t reserved;
    };

    std::vector<uint8_t> build_hevc_vps_sps_pps_annex_b(const hevc_header_params& params);
}
