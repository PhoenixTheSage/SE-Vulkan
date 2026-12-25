struct DisplayState {
    VkDescriptorSetLayout layout{}, warp_layout{};
    VkPipelineLayout pipeline_layout{}, warp_pipeline_layout{};
    VkPipeline upscale{}, interpolate{};
    Image color[2]{}, interpolant{}, zero{}, depth_copy[2]{};
    Buffer constants[3]{}; // [0] upscale, [1..2] warp per frame slot
    VkSemaphore acquire[2]{}; // per frame slot: the generated frame's swapchain image
    uint32_t width{}, height{}, index{}, depth_w{}, depth_h{}, depth_index{};
    uint8_t visited[3]{}, depth_visited[2]{};
    bool ready{}, interpolant_ready{}, zero_ready{}, depth_ready{}, upscale_ready{};
    VkImageView compose{}, upscale_view{};
    VkImage upscale_handle{};
    uint32_t upscale_w{}, upscale_h{};
    // Warp planned by prepare_display. It runs after the AfterUpscale guests, so both frames carry their work.
    struct Warp { bool active{}, color_history{}; uint32_t write{}, in_w{}, in_h{}, out_w{}, out_h{}; VkImageView motion{}; } warp;
    uint32_t generated_index = UINT32_MAX; // acquired swapchain image of this frame's generated frame
};
DisplayState display_state;

void display_write_storage(VkDescriptorSet set, uint32_t binding, VkImageView view) {
    VkDescriptorImageInfo info{VK_NULL_HANDLE, view, VK_IMAGE_LAYOUT_GENERAL};
    VkWriteDescriptorSet write{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
    write.dstSet = set; write.dstBinding = binding; write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE; write.pImageInfo = &info;
    vkUpdateDescriptorSets(device, 1, &write, 0, nullptr);
}

void cleanup_display() noexcept {
    if (display_state.upscale) vkDestroyPipeline(device, display_state.upscale, nullptr);
    if (display_state.interpolate) vkDestroyPipeline(device, display_state.interpolate, nullptr);
    if (display_state.warp_pipeline_layout) vkDestroyPipelineLayout(device, display_state.warp_pipeline_layout, nullptr);
    if (display_state.warp_layout) vkDestroyDescriptorSetLayout(device, display_state.warp_layout, nullptr);
    if (display_state.pipeline_layout) vkDestroyPipelineLayout(device, display_state.pipeline_layout, nullptr);
    if (display_state.layout) vkDestroyDescriptorSetLayout(device, display_state.layout, nullptr);
    for (auto semaphore : display_state.acquire) if (semaphore) vkDestroySemaphore(device, semaphore, nullptr);
    for (auto& image : display_state.color) destroy_image(image);
    for (auto& image : display_state.depth_copy) destroy_image(image);
    destroy_image(display_state.interpolant); destroy_image(display_state.zero);
    for (auto& constants : display_state.constants) destroy_buffer(constants);
    display_state = {};
}

VkPipeline display_load(const char* name, VkPipelineLayout layout, bool warp) {
    auto path = std::filesystem::path(shader_directory) / name;
    std::ifstream file(path, std::ios::binary | std::ios::ate);
    if (!file || file.tellg() < 20 || file.tellg() > 1024 * 1024 || file.tellg() % 4) throw std::runtime_error(std::string(name) + " missing");
    std::vector<uint32_t> code(static_cast<size_t>(file.tellg()) / 4);
    file.seekg(0); file.read(reinterpret_cast<char*>(code.data()), code.size() * 4);
    SpvReflectShaderModule reflected{};
    auto module = world_shader(code.data(), code.size() * 4, VK_SHADER_STAGE_COMPUTE_BIT, reflected);
    bool valid = reflected.descriptor_binding_count == (warp ? 9u : 6u) && !reflected.push_constant_block_count;
    for (uint32_t i = 0; i < reflected.descriptor_binding_count; ++i) {
        auto& binding = reflected.descriptor_bindings[i];
        valid &= binding.set == 0 && binding.count == 1;
        bool sampled = binding.descriptor_type == SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLED_IMAGE
            && (binding.binding == 1 || binding.binding == 2 || binding.binding == 3 || (warp && binding.binding >= 6 && binding.binding <= 8));
        valid &= (binding.binding == 0 && binding.descriptor_type == SPV_REFLECT_DESCRIPTOR_TYPE_UNIFORM_BUFFER && binding.block.size == 32)
            || sampled
            || (binding.binding == 4 && binding.descriptor_type == SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLER)
            || (binding.binding == 5 && binding.descriptor_type == SPV_REFLECT_DESCRIPTOR_TYPE_STORAGE_IMAGE);
    }
    spvReflectDestroyShaderModule(&reflected);
    if (!valid) { vkDestroyShaderModule(device, module, nullptr); throw std::runtime_error(std::string(name) + " interface changed"); }
    VkComputePipelineCreateInfo info{VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO};
    info.stage = {VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, nullptr, 0, VK_SHADER_STAGE_COMPUTE_BIT, module, "main", nullptr};
    info.layout = layout;
    VkPipeline pipeline{};
    auto result = vkCreateComputePipelines(device, pipeline_cache, 1, &info, nullptr, &pipeline);
    vkDestroyShaderModule(device, module, nullptr);
    check(result, "display compute pipeline");
    return pipeline;
}

void init_display() {
    if (display_state.upscale) return;
    VkDescriptorSetLayoutBinding bindings[]{
        {0, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {1, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {2, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {3, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {4, VK_DESCRIPTOR_TYPE_SAMPLER, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {5, VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
    };
    VkDescriptorSetLayoutCreateInfo layout{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    layout.bindingCount = 6; layout.pBindings = bindings;
    check(vkCreateDescriptorSetLayout(device, &layout, nullptr, &display_state.layout), "display descriptors");
    display_state.pipeline_layout = world_pipeline_layout(display_state.layout);
    display_state.upscale = display_load("display_upscale_cs.spv", display_state.pipeline_layout, false);
    VkDescriptorSetLayoutBinding warp_bindings[]{
        {0, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {1, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {2, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {3, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {4, VK_DESCRIPTOR_TYPE_SAMPLER, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {5, VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {6, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {7, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
        {8, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr},
    };
    VkDescriptorSetLayoutCreateInfo warp_layout{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    warp_layout.bindingCount = 9; warp_layout.pBindings = warp_bindings;
    check(vkCreateDescriptorSetLayout(device, &warp_layout, nullptr, &display_state.warp_layout), "framegen descriptors");
    display_state.warp_pipeline_layout = world_pipeline_layout(display_state.warp_layout);
    display_state.interpolate = display_load("display_interpolate_cs.spv", display_state.warp_pipeline_layout, true);
    display_state.constants[0] = make_buffer(32, VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT, true);
    for (int i = 1; i < 3; ++i) display_state.constants[i] = make_buffer(32, VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT, true);
    guest_ensure_samplers();
}

Image display_target(Image image, uint32_t width, uint32_t height) {
    if (image.view && display_state.width == width && display_state.height == height) return image;
    if (image.handle) retire_image(image);
    return make_image(width, height, VK_FORMAT_R16G16B16A16_SFLOAT,
        VK_IMAGE_USAGE_STORAGE_BIT | VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT,
        VK_IMAGE_ASPECT_COLOR_BIT);
}

void display_dispatch(VkCommandBuffer cmd, VkPipeline pipeline, Image& dest, int dest_slot, VkImageView current, VkImage source, VkImageView history, VkImageView motion, float history_weight, Buffer& constants, uint32_t in_w, uint32_t in_h, uint32_t out_w, uint32_t out_h) {
    float values[]{float(in_w), float(in_h), float(out_w), float(out_h), history_weight, 0.f, guest.frame.jitter_x, guest.frame.jitter_y};
    std::memcpy(constants.mapped, values, sizeof(values));
    check(vmaFlushAllocation(allocator, constants.memory, 0, 32), "flush display constants");
    barrier(cmd, source, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
        VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,
        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    bool first = dest_slot < 0 || dest_slot > 2 || !display_state.visited[dest_slot];
    VkImageLayout previous = first ? VK_IMAGE_LAYOUT_UNDEFINED : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    if (dest_slot >= 0 && dest_slot < 3) display_state.visited[dest_slot] = 1;
    barrier(cmd, dest.handle, previous, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_ASPECT_COLOR_BIT,
        previous == VK_IMAGE_LAYOUT_UNDEFINED ? VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,
        previous == VK_IMAGE_LAYOUT_UNDEFINED ? 0 : VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,
        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT);
    auto set = world_set(world.slots[slot_index], display_state.layout);
    world_write_buffer(set, 0, constants, 32, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);
    world_write_image(set, 1, current);
    world_write_image(set, 2, history ? history : current);
    world_write_image(set, 3, motion ? motion : display_state.zero.view);
    world_write_image(set, 4, {}, guest.samplers[1], true);
    display_write_storage(set, 5, dest.view);
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, display_state.pipeline_layout, 0, 1, &set, 0, nullptr);
    vkCmdDispatch(cmd, (out_w + 7) / 8, (out_h + 7) / 8, 1);
    barrier(cmd, dest.handle, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
        VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT | VK_ACCESS_2_TRANSFER_READ_BIT);
}

struct FgLive {
    std::mutex mu;
    SevkFrameGenStatus status{};
    uint32_t generate_count{}, skip_count{}, game_presents{}, display_presents{}, used_velocity{};
    float game_fps{}, display_fps{}, scale_x{1.f}, scale_y{1.f};
    std::chrono::steady_clock::time_point window{}, last_game{}, refresh_probe{}, cap_changed{};
    double interval{}; // smoothed seconds between real frames
    double to_real_ms{}, to_generated_ms{}; // smoothed time on screen of the generated and of the real frame
    double split{}, slack_ms{}, queue_ms{}, acquire_ms{}, gpu_ms{}, generated_call_ms{}, real_call_ms{}; // smoothed waits: recording for a present and an image, worker for the GPU and in vkQueuePresentKHR
    bool have_game{}, refresh_capped{}, last_failed{}, probed{};
    int refresh_hz{};
    char path[64]{};
    char error[192]{};
    char evidence[192]{};
};

static FgLive& fg_live() { static FgLive live; return live; }

static void fg_roll_fps(FgLive& live, std::chrono::steady_clock::time_point now) {
    if (live.window.time_since_epoch().count() == 0) { live.window = now; return; }
    auto elapsed = now - live.window;
    if (elapsed < std::chrono::milliseconds(500)) return;
    float seconds = std::chrono::duration<float>(elapsed).count();
    if (seconds > 0.f) {
        live.game_fps = live.game_presents / seconds;
        live.display_fps = live.display_presents / seconds;
    }
    live.game_presents = live.display_presents = 0;
    live.window = now;
}

static void fg_probe_refresh(FgLive& live, void* window) {
    auto now = std::chrono::steady_clock::now();
    if (live.probed && now - live.refresh_probe < std::chrono::seconds(2)) return;
    live.refresh_probe = now;
    live.probed = true;
    int hz = 0;
#ifdef _WIN32
    // The monitor the window is on, not the primary one.
    MONITORINFOEXW monitor{};
    monitor.cbSize = sizeof(monitor);
    const wchar_t* name = window && GetMonitorInfoW(MonitorFromWindow(static_cast<HWND>(window), MONITOR_DEFAULTTONEAREST), reinterpret_cast<MONITORINFO*>(&monitor)) ? monitor.szDevice : nullptr;
    DEVMODEW mode{};
    mode.dmSize = sizeof(mode);
    if (EnumDisplaySettingsW(name, ENUM_CURRENT_SETTINGS, &mode) && mode.dmDisplayFrequency >= 30 && mode.dmDisplayFrequency <= 1000)
        hz = int(mode.dmDisplayFrequency);
#else
    (void)window;
#endif
    if (hz >= 30) live.refresh_hz = hz;
}

void fg_assign(const char* path, const char* error, float scale_x, float scale_y, bool velocity, const char* source = nullptr, const char* reactive = "none") {
    auto& live = fg_live();
    std::lock_guard<std::mutex> lock(live.mu);
    std::snprintf(live.path, sizeof(live.path), "%s", path ? path : "");
    std::snprintf(live.error, sizeof(live.error), "%s", error ? error : "");
    live.scale_x = scale_x;
    live.scale_y = scale_y;
    live.used_velocity = velocity ? 1u : 0u;
    const char* named = source && source[0] ? source : (velocity ? "renderer/object-motion" : "none");
    std::snprintf(live.evidence, sizeof(live.evidence),
        "Present source=%s scale=%.3f,%.3f scene=preHUD reset=%s volumeReactive=%s",
        named, scale_x, scale_y, live.path, reactive && reactive[0] ? reactive : "none");
}

void fg_count_skip() { auto& live = fg_live(); std::lock_guard<std::mutex> lock(live.mu); ++live.skip_count; }

// The game already fills the display, so a second frame per refresh is never seen whole. Judged on the smoothed
// real-frame interval: the time since the last frame, read while the next one records, is only part of an interval
// and called 120 fps "capped" on a 240 Hz display. A decision holds for a second, so the cost of generating cannot
// flip it back and forth.
bool fg_refresh_blocked() {
    auto& live = fg_live();
    std::lock_guard<std::mutex> lock(live.mu);
    fg_probe_refresh(live, native_window);
    if (live.refresh_hz < 30 || live.interval <= 0.0) return live.refresh_capped = false;
    double ratio = live.interval * live.refresh_hz;
    bool capped = ratio < (live.refresh_capped ? 1.25 : 1.12);
    auto now = std::chrono::steady_clock::now();
    if (capped != live.refresh_capped && now - live.cap_changed >= std::chrono::seconds(1)) {
        live.refresh_capped = capped;
        live.cap_changed = now;
    }
    return live.refresh_capped;
}

void fg_note_game() {
    if (!swapchain) return;
    auto& live = fg_live();
    std::lock_guard<std::mutex> lock(live.mu);
    auto now = std::chrono::steady_clock::now();
    if (live.have_game) {
        double seconds = std::chrono::duration<double>(now - live.last_game).count();
        if (seconds < 0.25) live.interval = live.interval > 0.0 ? live.interval * 0.95 + seconds * 0.05 : seconds;
    }
    live.last_game = now;
    live.have_game = true;
    ++live.game_presents;
    ++live.display_presents;
    fg_roll_fps(live, now);
}

void fg_presented() {
    auto& live = fg_live();
    std::lock_guard<std::mutex> lock(live.mu);
    ++live.generate_count;
    live.last_failed = false;
    ++live.display_presents;
    fg_roll_fps(live, std::chrono::steady_clock::now());
}

// How long each half of the pair stayed up. Even halves are the point of generating; the status page shows them.
void fg_note_split(bool split) {
    auto& live = fg_live();
    std::lock_guard<std::mutex> lock(live.mu);
    live.split = live.split * 0.95 + (split ? 0.05 : 0.0);
}

void fg_note_wait(double FgLive::* wait, uint64_t begin_ns) {
    double ms = double(present_clock() - begin_ns) / 1e6;
    auto& live = fg_live();
    std::lock_guard<std::mutex> lock(live.mu);
    live.*wait = live.*wait * 0.95 + ms * 0.05;
}

void fg_note_pacing(double to_real_ms, double to_generated_ms) {
    auto& live = fg_live();
    std::lock_guard<std::mutex> lock(live.mu);
    live.to_real_ms = live.to_real_ms > 0.0 ? live.to_real_ms * 0.95 + to_real_ms * 0.05 : to_real_ms;
    if (to_generated_ms > 0.0) live.to_generated_ms = live.to_generated_ms > 0.0 ? live.to_generated_ms * 0.95 + to_generated_ms * 0.05 : to_generated_ms;
}

void fg_present_failed(const char* path, const char* error) {
    auto& live = fg_live();
    std::lock_guard<std::mutex> lock(live.mu);
    std::snprintf(live.path, sizeof(live.path), "%s", path ? path : "fail");
    std::snprintf(live.error, sizeof(live.error), "%s", error ? error : "");
    live.last_failed = true;
}

void fg_publish() {
    auto& live = fg_live();
    std::lock_guard<std::mutex> lock(live.mu);
    SevkFrameGenStatus status{};
    status.size = sizeof(status);
    status.abi_version = SEVK_ABI_VERSION;
    status.enabled = (display_flags & 2) ? 1u : 0u;
    status.loaded = display_state.interpolate ? 1u : 0u;
    status.ready = display_state.interpolate && display_state.ready && display_state.depth_ready ? 1u : 0u;
    status.eligible = !fg_denied ? 1u : 0u;
    status.vsync = vsync ? 1u : 0u;
    status.refresh_hz = uint32_t(std::max(0, live.refresh_hz));
    status.width = display_state.width ? display_state.width : extent.width;
    status.height = display_state.height ? display_state.height : extent.height;
    status.generate_count = live.generate_count;
    status.skip_count = live.skip_count;
    status.used_velocity = live.used_velocity;
    status.last_failed = live.last_failed ? 1u : 0u;
    status.game_fps = live.game_fps;
    status.display_fps = live.display_fps;
    status.mv_scale_x = live.scale_x;
    status.mv_scale_y = live.scale_y;
    std::snprintf(status.path, sizeof(status.path), "%s", live.path[0] ? live.path : "off");
    std::snprintf(status.error, sizeof(status.error), "%s", live.error);
    std::snprintf(status.device, sizeof(status.device), "%s", stats.device_name);
    std::snprintf(status.evidence, sizeof(status.evidence), "%s", live.evidence[0] ? live.evidence : "Motion vectors: no evaluate attempted");
    if (live.to_real_ms > 0.0 && fg_generating.load(std::memory_order_relaxed)) {
        size_t used = std::strlen(status.evidence);
        std::snprintf(status.evidence + used, sizeof(status.evidence) - used, " pacing=%.1f+%.1fms split=%.0f%% wait=%.1f/%.1f/%.1f call=%.1f/%.1f", live.to_real_ms, live.to_generated_ms,
            live.split * 100.0, live.slack_ms, live.queue_ms + live.acquire_ms, live.gpu_ms, live.generated_call_ms, live.real_call_ms);
    }
    live.status = status;
}

static int fg_copy_status(SevkFrameGenStatus* out) {
    if (!out || out->size != sizeof(SevkFrameGenStatus) || out->abi_version != SEVK_ABI_VERSION) return -1;
    auto& live = fg_live();
    std::lock_guard<std::mutex> lock(live.mu);
    uint32_t size = out->size;
    *out = live.status;
    out->size = size;
    out->abi_version = SEVK_ABI_VERSION;
    return 0;
}

void display_store_depth(VkCommandBuffer cmd, Image& dest, bool known) {
    auto& src = world.gbuffer[3];
    barrier(cmd, src.handle, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_ASPECT_DEPTH_BIT,
        VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,
        VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_READ_BIT);
    barrier(cmd, dest.handle, known ? VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_ASPECT_DEPTH_BIT,
        known ? VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT : VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT, known ? VK_ACCESS_2_SHADER_SAMPLED_READ_BIT : 0,
        VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_WRITE_BIT);
    VkImageCopy region{};
    region.srcSubresource = {VK_IMAGE_ASPECT_DEPTH_BIT, 0, 0, 1};
    region.dstSubresource = {VK_IMAGE_ASPECT_DEPTH_BIT, 0, 0, 1};
    region.extent = {display_state.depth_w, display_state.depth_h, 1};
    vkCmdCopyImage(cmd, src.handle, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, dest.handle, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
    barrier(cmd, src.handle, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_DEPTH_BIT,
        VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_READ_BIT,
        VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    barrier(cmd, dest.handle, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_DEPTH_BIT,
        VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_WRITE_BIT,
        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
}

void display_warp(VkCommandBuffer cmd, int write, VkImageView current, VkImage current_image, VkImageView history, VkImageView motion, VkImageView depth, VkImageView previous_depth, float scale_x, float scale_y, uint32_t out_w, uint32_t out_h, VkImageView reactive, uint32_t has_reactive) {
    struct Constants { uint32_t width, height; float inv_width, inv_height, scale_x, scale_y; uint32_t inverted, reactive; };
    static_assert(sizeof(Constants) == 32, "framegen constants are 32 bytes");
    Constants values{out_w, out_h, 1.f / float(out_w), 1.f / float(out_h), scale_x, scale_y, 1u, has_reactive};
    auto& constants = display_state.constants[1 + slot_index];
    std::memcpy(constants.mapped, &values, sizeof(values));
    check(vmaFlushAllocation(allocator, constants.memory, 0, 32), "flush framegen constants");
    auto& dest = display_state.interpolant;
    // An upscaler or an AfterUpscale guest may have written it last.
    barrier(cmd, current_image, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
        VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT, VK_ACCESS_2_MEMORY_WRITE_BIT,
        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    bool first = !display_state.visited[2];
    display_state.visited[2] = 1;
    barrier(cmd, dest.handle, first ? VK_IMAGE_LAYOUT_UNDEFINED : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_ASPECT_COLOR_BIT,
        // The previous frame's present pass reads it in the fragment stage and may still be on the GPU.
        first ? VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,
        first ? 0 : VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,
        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT);
    auto set = world_set(world.slots[slot_index], display_state.warp_layout);
    world_write_buffer(set, 0, constants, 32, VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);
    world_write_image(set, 1, current);
    world_write_image(set, 2, history);
    world_write_image(set, 3, motion);
    world_write_image(set, 4, {}, guest.samplers[1], true);
    display_write_storage(set, 5, dest.view);
    world_write_image(set, 6, depth);
    world_write_image(set, 7, previous_depth);
    world_write_image(set, 8, has_reactive && reactive ? reactive : display_state.zero.view);
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, display_state.interpolate);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, display_state.warp_pipeline_layout, 0, 1, &set, 0, nullptr);
    vkCmdDispatch(cmd, (out_w + 7) / 8, (out_h + 7) / 8, 1);
    // The present pass samples this as a texture. Tonemap bytes stay encoded
    // until that pass decodes them; a transfer blit would encode them again.
    barrier(cmd, dest.handle, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
        VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT | VK_ACCESS_2_TRANSFER_READ_BIT);
    (void)write;
}

// Records the generated frame's swapchain pass into the frame's own command buffer, after the real one. compose_world
// already wrote the composition dimensions both passes read, and prepared this frame's HUD depth.
void record_generated_color(VkCommandBuffer cmd, uint32_t index) {
    // Same grade as the real swapchain pass. Stock tonemap stores encoded sRGB
    // in UNORM; post.compose decodes it and the sRGB attachment encodes once.
    // A raw blit of those bytes onto an sRGB image encodes them a second time
    // and blows the highlights out. Sprites are drawn after the grade, the
    // same order as the real frame, so HUD and menus are on the generated image.
    VkImage image = swap_images[index];
    bool known = index < image_initialized.size() && image_initialized[index];
    // Chain the layout transition to the acquire wait even on first use.
    // UNDEFINED discards contents; it does not make WSI acquisition optional.
    barrier(cmd, image, known ? VK_IMAGE_LAYOUT_PRESENT_SRC_KHR : VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
        VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT, known ? VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT : 0,
        VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT, VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
    barrier(cmd, depth.handle, VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL, VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL, VK_IMAGE_ASPECT_DEPTH_BIT,
        VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT, VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
        VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,
        VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT);
    VkRenderingAttachmentInfo color{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};
    color.imageView = swap_views[index];
    color.imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
    color.loadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    color.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    VkRenderingAttachmentInfo depth_attachment{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};
    depth_attachment.imageView = depth.view;
    depth_attachment.imageLayout = VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL;
    depth_attachment.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
    depth_attachment.storeOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    depth_attachment.clearValue.depthStencil = {0, 0};
    VkRenderingInfo rendering{VK_STRUCTURE_TYPE_RENDERING_INFO};
    rendering.renderArea = {{0, 0}, extent};
    rendering.layerCount = 1;
    rendering.colorAttachmentCount = 1;
    rendering.pColorAttachments = &color;
    rendering.pDepthAttachment = &depth_attachment;
    vkCmdBeginRendering(cmd, &rendering);
    auto& wslot = world.slots[slot_index];
    auto set = world_light_set(wslot);
    world_write_image(set, 152, display_state.interpolant.view);
    VkPipeline grade = post.output && post.compose ? post.compose : world.compose;
    if (grade) world_fullscreen(cmd, grade, set, world.light_pipeline_layout);
    if (transparency.output_depth_ready) render_output_billboards(cmd, wslot);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout, 0, 1, &slots[slot_index].descriptor, 0, nullptr);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout, 2, 1, &shadow_descriptor, 0, nullptr);
    emit_sprites(cmd, extent, frame_sprites.data(), static_cast<uint32_t>(frame_sprites.size()),
        sprite_pipeline, additive_pipeline, sprite_premul_pipeline, sprite_premul_additive_pipeline,
        sprite_w ? float(sprite_w) : float(extent.width), sprite_h ? float(sprite_h) : float(extent.height), true);
    vkCmdEndRendering(cmd);
    barrier(cmd, image, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VK_IMAGE_LAYOUT_PRESENT_SRC_KHR, VK_IMAGE_ASPECT_COLOR_BIT,
        VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT, VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT, VK_PIPELINE_STAGE_2_NONE, 0);
}

// Frame generation runs this frame. While it cannot help, nothing is copied, warped or kept for it, and the motion
// target is not drawn on its behalf (fg_generating). Warm-up lets motion producers restart before a warp trusts them.
std::atomic<bool> fg_generating{false};
uint32_t fg_warmup{};
bool fg_admit() {
    const char* path = nullptr; const char* why = "";
    if (!(display_flags & 2)) { fg_generating = false; display_state.depth_ready = false; return false; }
    if (vsync) { path = "vsync"; why = "Turn VSync off. With VSync on the extra frame waits a refresh and halves FPS."; }
    else if (!swapchain || fg_denied || !swap_for_generated || (actual_present_mode != VK_PRESENT_MODE_IMMEDIATE_KHR && actual_present_mode != VK_PRESENT_MODE_MAILBOX_KHR)) {
        path = "no-immediate"; why = "Neither immediate nor mailbox present is available, so the extra frame would queue."; }
    else if (!paced_presents() || swap_spare_images < 3) { path = "no-pacing"; why = "The present worker or a spare swapchain image is unavailable, so the extra frame cannot be paced."; }
    else if (fg_refresh_blocked()) path = "refresh-cap";
    if (path) {
        fg_generating = false; display_state.depth_ready = false;
        fg_assign(path, why, 1.f, 1.f, false);
        return false;
    }
    if (!fg_generating.exchange(true)) { fg_warmup = 4; display_state.depth_ready = false; }
    return true;
}

// Acquires the generated frame's image without waiting: the frame is dropped when none is free.
bool acquire_generated_image() {
    auto& semaphore = display_state.acquire[slot_index];
    if (!semaphore) {
        VkSemaphoreCreateInfo info{VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO};
        check(vkCreateSemaphore(device, &info, nullptr, &semaphore), "display acquire semaphore");
    }
    uint32_t index = 0;
    std::lock_guard exclusive(queue_mutex);
    VkResult acquired = reflex.host_call([&]{return vkAcquireNextImageKHR(device, swapchain, 0, semaphore, VK_NULL_HANDLE, &index);});
    if (acquired == VK_ERROR_OUT_OF_DATE_KHR) surface_dirty = true;
    if (acquired != VK_SUCCESS && acquired != VK_SUBOPTIMAL_KHR) return false;
    display_state.generated_index = index;
    return true;
}

// Runs the planned warp once the real swapchain image is acquired and AfterUpscale guests have drawn.
void display_run_warp(VkCommandBuffer cmd) {
    auto plan = display_state.warp;
    display_state.warp = {};
    if (!plan.active) return;
    if (!target_ready || frame_decoupled) { display_state.depth_ready = false; return; }
    uint32_t write = plan.write, in_w = plan.in_w, in_h = plan.in_h, out_w = plan.out_w, out_h = plan.out_h;
    VkImageView motion = plan.motion;
    bool motion_ok = world.motion.view && world.motion_w == in_w && world.motion_h == in_h;
    float scale_x = in_w ? float(out_w) / float(in_w) : 1.f;
    float scale_y = in_h ? float(out_h) / float(in_h) : 1.f;
    VkImageView anomaly_view{}, reactive_view{};
    VkImage anomaly_image{}, reactive_image{};
    uint32_t anomaly_w = 0, anomaly_h = 0, reactive_w = 0, reactive_h = 0;
    bool anomaly = guest_catalog_view(kGuestCatalogVelocity, anomaly_view, anomaly_image, anomaly_w, anomaly_h);
    bool reactive = guest_catalog_view(kGuestCatalogVolumeReactive, reactive_view, reactive_image, reactive_w, reactive_h);
    const char* source = anomaly ? "Anomaly/velocity" : (motion_ok ? "renderer/object-motion" : "none");
    const char* reactive_name = reactive ? "current" : "none";
    if (anomaly) {
        motion = anomaly_view;
        motion_ok = true;
        scale_x = float(out_w) / float(anomaly_w);
        scale_y = float(out_h) / float(anomaly_h);
    }
    if (!world.gbuffer[3].handle) {
        fg_assign("no-scene", "", scale_x, scale_y, false, source, reactive_name);
        return;
    }
    if (display_state.depth_w != in_w || display_state.depth_h != in_h || !display_state.depth_copy[0].view) {
        for (auto& image : display_state.depth_copy) if (image.handle) retire_image(image);
        display_state.depth_copy[0] = make_image(in_w, in_h, VK_FORMAT_D32_SFLOAT, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, VK_IMAGE_ASPECT_DEPTH_BIT);
        display_state.depth_copy[1] = make_image(in_w, in_h, VK_FORMAT_D32_SFLOAT, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, VK_IMAGE_ASPECT_DEPTH_BIT);
        display_state.depth_w = in_w;
        display_state.depth_h = in_h;
        display_state.depth_ready = false;
        display_state.depth_visited[0] = display_state.depth_visited[1] = 0;
        display_state.depth_index = 0;
    }
    uint32_t depth_write = display_state.depth_index & 1u;
    display_store_depth(cmd, display_state.depth_copy[depth_write], display_state.depth_visited[depth_write] != 0);
    display_state.depth_visited[depth_write] = 1;
    bool warming = fg_warmup != 0;
    if (warming) --fg_warmup;
    bool history = plan.color_history && display_state.depth_ready && motion_ok && !warming && (!anomaly || guest.frame.history_valid != 0);
    VkImageView current_depth = display_state.depth_copy[depth_write].view;
    VkImageView previous_depth = display_state.depth_copy[depth_write ^ 1u].view;
    display_state.depth_index ^= 1u;
    display_state.depth_ready = true;
    if (!history) {
        fg_count_skip();
        const char* why = anomaly && guest.frame.history_valid == 0
            ? "Anomaly velocity history is invalid."
            : (motion_ok || warming ? "" : "Object motion is not ready; presenting real frames only.");
        fg_assign("seed", why, scale_x, scale_y, motion_ok, source, reactive_name);
        return;
    }
    if (!acquire_generated_image()) {
        fg_count_skip();
        fg_assign("no-image", "No free swapchain image for the generated frame; presenting the real frame only.", scale_x, scale_y, motion_ok, source, reactive_name);
        return;
    }
    auto sample_catalog = [&](VkImage image) {
        barrier(cmd, image, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
            VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT, VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT | VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,
            VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    };
    if (anomaly) sample_catalog(anomaly_image);
    if (reactive) sample_catalog(reactive_image);
    display_warp(cmd, int(write), display_state.color[write].view, display_state.color[write].handle, display_state.color[write ^ 1u].view, motion, current_depth, previous_depth, scale_x, scale_y, out_w, out_h, reactive ? reactive_view : display_state.zero.view, reactive ? 1u : 0u);
    display_state.interpolant_ready = true;
    fg_assign("interpolated", "", scale_x, scale_y, true, source, reactive_name);
}

VkImageView prepare_display(VkCommandBuffer cmd) {
    display_state.interpolant_ready = false;
    display_state.warp = {};
    display_state.compose = {};
    bool upscale = (display_flags & 4) != 0;
    bool generated = fg_admit();
    bool ngx_on = ngx_active();
    bool fsr_on = fsr_active();
    bool guest_output=std::any_of(guest.passes.begin(),guest.passes.end(),[](const auto& pass){
        if(pass.mark!=6 || !pass.pipeline || (pass.flags&16384u))return false;
        if(pass.storage==kGuestHdr)return true;
        return std::any_of(std::begin(pass.sampled),std::end(pass.sampled),[](auto image){return image==kGuestUpscale;});
    });
    if (!upscale && !generated && !ngx_on && !fsr_on && !guest_output) return {};
    VkImageView source_view = post.output && post.output->image.view ? post.output->image.view : world.hdr.view;
    VkImage source = post.output && post.output->image.view ? post.output->image.handle : world.hdr.handle;
    if (!source_view || !source) {
        if (generated) fg_assign("no-scene", "", 1.f, 1.f, false);
        return {};
    }
    uint32_t out_w = std::max(1u, extent.width), out_h = std::max(1u, extent.height);
    uint32_t in_w = std::max(1u, world.width ? world.width : extent.width), in_h = std::max(1u, world.height ? world.height : extent.height);
    init_display();
    bool resized = display_state.width != out_w || display_state.height != out_h;
    display_state.color[0] = display_target(display_state.color[0], out_w, out_h);
    display_state.color[1] = display_target(display_state.color[1], out_w, out_h);
    display_state.interpolant = display_target(display_state.interpolant, out_w, out_h);
    if (!display_state.zero.view) display_state.zero = make_image(1, 1, VK_FORMAT_R16G16_SFLOAT, VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT, VK_IMAGE_ASPECT_COLOR_BIT);
    if (!display_state.zero_ready) {
        barrier(cmd, display_state.zero.handle, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
            VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT, 0, VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_WRITE_BIT);
        VkClearColorValue black{}; VkImageSubresourceRange range{VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdClearColorImage(cmd, display_state.zero.handle, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &black, 1, &range);
        barrier(cmd, display_state.zero.handle, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
            VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_WRITE_BIT, VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
        display_state.zero_ready = true;
    }
    if (resized) { display_state.ready = false; display_state.width = out_w; display_state.height = out_h; display_state.visited[0] = display_state.visited[1] = display_state.visited[2] = 0; }
    uint32_t write = display_state.index & 1;
    bool motion_ok = world.motion.view && world.motion_w == in_w && world.motion_h == in_h;
    VkImageView motion = motion_ok ? world.motion.view : display_state.zero.view;
    // DLSS or FSR already upscaled the AfterTonemap image (ngx_from_tonemap / fsr_from_tonemap).
    bool ngx = display_state.upscale_ready;
    // Frame generation alone also copies this way: the generated frame must be scaled exactly like the real one, and
    // the temporal pass's 16 samples a pixel are not needed for a copy.
    if (!ngx && !upscale) {
        // Ordinary AfterUpscale packs get the same bilinear output that the
        // stock compose samples. Do not enable a temporal/filtering algorithm.
        auto& target=display_state.color[write];
        bool fresh=!display_state.visited[write];
        barrier(cmd,source,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,
            VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,VK_ACCESS_2_MEMORY_READ_BIT|VK_ACCESS_2_MEMORY_WRITE_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT);
        barrier(cmd,target.handle,fresh?VK_IMAGE_LAYOUT_UNDEFINED:VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,
            VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,fresh?0:VK_ACCESS_2_MEMORY_READ_BIT|VK_ACCESS_2_MEMORY_WRITE_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT);
        VkImageBlit blit{};blit.srcSubresource=blit.dstSubresource={VK_IMAGE_ASPECT_COLOR_BIT,0,0,1};
        blit.srcOffsets[1]={int(in_w),int(in_h),1};blit.dstOffsets[1]={int(out_w),int(out_h),1};
        vkCmdBlitImage(cmd,source,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,target.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&blit,VK_FILTER_LINEAR);
        barrier(cmd,source,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,
            VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT,VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,VK_ACCESS_2_MEMORY_READ_BIT);
        barrier(cmd,target.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,
            VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,VK_ACCESS_2_MEMORY_READ_BIT);
        display_state.visited[write]=1;
    }
    else if (!ngx) display_dispatch(cmd, display_state.upscale, display_state.color[write], int(write), source_view, source,
        display_state.ready ? display_state.color[write ^ 1].view : display_state.zero.view, motion,
        upscale && display_state.ready ? 0.9f : 0.f, display_state.constants[0], in_w, in_h, out_w, out_h);
    if (generated) display_state.warp = {true, display_state.ready, write, in_w, in_h, out_w, out_h, motion};
    display_state.index ^= 1;
    display_state.ready = true;
    display_state.compose = (upscale || ngx || guest_output) ? display_state.color[write].view : VkImageView{};
    if(display_state.compose){display_state.upscale_ready=true;display_state.upscale_view=display_state.color[write].view;
        display_state.upscale_handle=display_state.color[write].handle;display_state.upscale_w=out_w;display_state.upscale_h=out_h;}
    return display_state.compose;
}

// Paced presentation. The generated frame shows the midpoint between the previous real frame and this one, so it goes
// first and the real frame follows half an interval later. A worker holds the pair: the recording thread never waits
// for the GPU or for the pacing, and at most one earlier pair may be outstanding when it acquires (wait_paced).
// Frames without a generated partner use the same queue while the swapchain is built for generation, to keep order.
struct GeneratedPresent { uint32_t index = UINT32_MAX; VkSemaphore semaphore{}; };
struct PacedPresents {
    std::thread thread; std::mutex mutex; std::condition_variable cv; std::deque<std::function<PresentResult()>> tasks; std::vector<PresentResult> results;
    bool busy{}, stopping{}, held{}; uint32_t unsubmitted{}; uint64_t due_ns{}, release_value{}; std::atomic<bool> release{}; VkSemaphore head{}; uint64_t head_value{}; uint64_t last_queued_ns{}, last_real_ns{}; double interval_ns{};
} paced;
bool swap_for_generated{}; // the swapchain has the spare images and present mode generation needs
bool paced_presents() const { return swap_for_generated && swapchain && async_present && !frame_decoupled; }

// Waits until `target`, or until `stop` when given. sleep_until follows the system timer (up to 15.6 ms); a
// high-resolution timer plus a short spin holds about 0.1 ms.
static void paced_wait_until(uint64_t target, const std::atomic<bool>* stop = nullptr) {
#ifdef _WIN32
    struct Timer { HANDLE handle = CreateWaitableTimerExW(nullptr, nullptr, 0x2 /* HIGH_RESOLUTION */, TIMER_ALL_ACCESS); ~Timer() { if (handle) CloseHandle(handle); } };
    static thread_local Timer timer;
    for (;;) {
        uint64_t now = present_clock();
        if (now >= target || (stop && stop->load(std::memory_order_acquire))) return;
        // With `stop` the sleep is cut into short pieces, so a release is noticed within about half a millisecond.
        uint64_t sleep = target - now > 700000 ? target - now - 500000 : 0;
        if (stop) sleep = std::min<uint64_t>(sleep, 500000);
        if (!timer.handle || !sleep) { YieldProcessor(); continue; }
        LARGE_INTEGER due; due.QuadPart = -int64_t(sleep / 100);
        if (SetWaitableTimer(timer.handle, &due, 0, nullptr, nullptr, FALSE)) WaitForSingleObject(timer.handle, 50);
    }
#else
    for (uint64_t now; (now = present_clock()) < target && !(stop && stop->load(std::memory_order_acquire));)
        std::this_thread::sleep_for(std::chrono::nanoseconds(stop ? std::min<uint64_t>(target - now, 200000) : target - now));
#endif
}

void paced_worker() {
    std::unique_lock lock(paced.mutex);
    for (;;) {
        paced.cv.wait(lock, [&]{ return paced.stopping || !paced.tasks.empty(); });
        if (paced.tasks.empty()) return;
        auto task = std::move(paced.tasks.front()); paced.tasks.pop_front(); paced.busy = true; lock.unlock();
        PresentResult result{VK_ERROR_DEVICE_LOST, 0, 0};
        try { result = task(); } catch (...) {}
        lock.lock(); paced.busy = false; paced.results.push_back(result); paced.cv.notify_all();
    }
}

// Applies finished presents on the calling thread after at most `outstanding` queued frames remain.
void wait_paced(size_t outstanding, bool propagate = true) {
    if (!paced.thread.joinable()) return;
    std::vector<PresentResult> done;
    { std::unique_lock lock(paced.mutex); paced.cv.wait(lock, [&]{ return paced.tasks.size() + (paced.busy ? 1u : 0u) <= outstanding; }); done.swap(paced.results); }
    for (auto& result : done) accept_present(result, propagate);
}

// Share of the frame interval between a generated frame and its real one. SE_VULKAN_FG_HOLD is for tests: above 1 the
// next frame always arrives while the real one is held, so every frame is submitted in halves at any frame rate.
static double paced_hold_fraction() {
    static const double value = []{ const char* text = std::getenv("SE_VULKAN_FG_HOLD"); double v = text ? std::atof(text) : 0.0; return v > 0.0 && v <= 4.0 ? v : 0.5; }();
    return value;
}

// Other work for the frame queue waits until the worker has submitted the second half of the last frame.
void wait_paced_submit() {
    if (!paced.thread.joinable() || std::this_thread::get_id() == paced.thread.get_id()) return;
    std::unique_lock lock(paced.mutex);
    if (!paced.unsubmitted) return;
    const uint64_t begin = present_clock();
    paced.cv.wait(lock, [&]{ return !paced.unsubmitted; });
    lock.unlock();
    fg_note_wait(&FgLive::queue_ms, begin);
}

// Called before a frame's GPU work is queued. The driver blocks a present until all work queued after it has finished
// too, so a real frame that is still held must reach vkQueuePresentKHR first. When it was held long enough it is
// presented now. Otherwise the GPU is the limit: `submit_head` queues only the first half of the frame and the real
// frame is presented when that half is done, which spaces the two flips without leaving the GPU idle.
// Returns whether the first half was submitted; the caller then hands the second to enqueue_paced.
template<class Fn> bool release_held(Fn&& submit_head, bool split) {
    if (!paced.thread.joinable()) return false;
    const uint64_t begin = present_clock();
    bool head = false;
    {
        std::unique_lock lock(paced.mutex);
        paced.cv.wait(lock, [&]{ return paced.held || (paced.tasks.empty() && !paced.busy); });
        if (paced.held) {
            uint64_t now = present_clock(), hold = uint64_t(paced.interval_ns * paced_hold_fraction());
            head = split && paced.due_ns > now && paced.due_ns - now > hold * 3 / 10;
            paced.release_value = head ? paced.head_value + 1 : 0;
        }
    }
    fg_note_wait(&FgLive::slack_ms, begin);
    if (head) {
        if (!paced.head) {
            VkSemaphoreTypeCreateInfo type{VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO}; type.semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE;
            VkSemaphoreCreateInfo info{VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO}; info.pNext = &type;
            check(vkCreateSemaphore(device, &info, nullptr, &paced.head), "frame half timeline");
        }
        submit_head(paced.head, ++paced.head_value);
    }
    fg_note_split(head);
    paced.release.store(true, std::memory_order_release);
    if (!head) wait_paced(0);
    return head;
}

void enqueue_paced(uint64_t completion, uint32_t index, GeneratedPresent generated, sevk_reflex::Output output, std::function<VkResult()> submit = {}) {
    if (!paced.thread.joinable()) {
        paced.stopping = false; paced.last_queued_ns = paced.last_real_ns = 0; paced.interval_ns = 0;
        paced.thread = std::thread([this]{
#ifdef _WIN32
            SetThreadDescription(GetCurrentThread(), L"Vulkan paced present");
            SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
#endif
            paced_worker(); });
    }
    descriptor_batch::flush();
    // Measured where frames are queued: the worker's own times contain the hold they would decide.
    const uint64_t queued = present_clock();
    if (paced.last_queued_ns && queued - paced.last_queued_ns < 250000000ull) {
        double elapsed = double(queued - paced.last_queued_ns);
        paced.interval_ns = paced.interval_ns > 0.0 ? paced.interval_ns * 0.9 + elapsed * 0.1 : elapsed;
    }
    paced.last_queued_ns = queued;
    auto task = [this, hold = uint64_t(std::min(paced.interval_ns * paced_hold_fraction(), 25e6)), chain = swapchain, completion, index, semaphore = present_semaphores[index], generated, output, submit]() -> PresentResult {
        uint64_t wait_begin = present_clock();
        if (submit) {
            VkResult submitted = submit();
            { std::lock_guard lock(paced.mutex); --paced.unsubmitted; }
            paced.cv.notify_all();
            if (submitted != VK_SUCCESS) return PresentResult{submitted, wait_begin, wait_begin};
        }
        VkSemaphoreWaitInfo wait_info{VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO}; wait_info.semaphoreCount = 1; wait_info.pSemaphores = &timeline; wait_info.pValues = &completion;
        vkWaitSemaphores(device, &wait_info, UINT64_MAX);
        fg_note_wait(&FgLive::gpu_ms, wait_begin);
        auto present = [&](uint32_t image, VkSemaphore wait_semaphore, sevk_reflex::Output identity) {
            VkPresentInfoKHR info{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};
            info.waitSemaphoreCount = 1; info.pWaitSemaphores = &wait_semaphore; info.swapchainCount = 1; info.pSwapchains = &chain; info.pImageIndices = &image;
            return reflex_present(queue, info, identity);
        };
        PresentResult result{VK_SUCCESS, 0, 0, wait_begin}; uint64_t shown = 0;
        if (generated.index != UINT32_MAX) {
            auto identity = output; identity.ordinal = UINT64_MAX;
            shown = present_clock();
            result.generated = present(generated.index, generated.semaphore, identity);
            fg_note_wait(&FgLive::generated_call_ms, shown);
            { std::lock_guard lock(paced.mutex); paced.due_ns = shown + hold; paced.release_value = 0; paced.release.store(false); paced.held = true; }
            paced.cv.notify_all();
            paced_wait_until(shown + hold, &paced.release);
            uint64_t head = 0;
            { std::lock_guard lock(paced.mutex); paced.held = false; if (paced.release.load()) head = paced.release_value; }
            if (head) {
                wait_info.pSemaphores = &paced.head; wait_info.pValues = &head;
                vkWaitSemaphores(device, &wait_info, UINT64_MAX);
            }
        }
        result.begin_ns = present_clock();
        if (shown) fg_note_pacing(double(result.begin_ns - shown) / 1e6, paced.last_real_ns && shown - paced.last_real_ns < 250000000ull ? double(shown - paced.last_real_ns) / 1e6 : 0.0);
        paced.last_real_ns = result.begin_ns;
        result.result = present(index, semaphore, output);
        result.end_ns = present_clock();
        fg_note_wait(&FgLive::real_call_ms, result.begin_ns);
        return result;
    };
    { std::lock_guard lock(paced.mutex); paced.tasks.push_back(std::move(task)); if (submit) ++paced.unsubmitted; }
    paced.cv.notify_all();
}

void stop_paced() {
    if (!paced.thread.joinable()) return;
    { std::lock_guard lock(paced.mutex); paced.stopping = true; }
    paced.release.store(true);
    paced.cv.notify_all(); paced.thread.join(); paced.results.clear();
}
