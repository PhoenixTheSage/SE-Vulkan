// Pack-owned upscalers: the Vulkan half of Anomaly's upscale-slot contract (Anomaly Docs/Extensibility.md,
// Slice AI 2026-12-21). On DX11 an upscaler plugin evaluates its own SDK and calls NotifyUpscaleComplete; here
// the renderer owns the command buffer, so it calls the registered owner's callback in the same place it runs
// DLSS and FSR: after AfterTonemap (mark 5), before AfterUpscale (mark 6) and compose. Registrations are
// process-wide like the NGX/FSR requests, so they survive device recreation. A callback runs only while its
// owner holds the upscale claim (sevk_set_upscale_owner, i.e. Anomaly ClaimUpscale).
struct UpscalerRegistration {
    std::string owner;
    SevkUpscaleCallback callback{};
    void* user{};
    float fraction{};
};
struct UpscalerRegistry {
    std::mutex mu;
    std::vector<UpscalerRegistration> entries;
};
static UpscalerRegistry& upscaler_registry() { static UpscalerRegistry registry; return registry; }

static int upscaler_register(const char* owner, SevkUpscaleCallback callback, void* user, float fraction) {
    if (!owner || !owner[0]) return -1;
    if (callback && !(fraction == 0.f || (fraction >= .25f && fraction <= 1.f))) return -1;
    if (ngx_same(owner, "se-dlss")) return -1; // the renderer's own NGX path owns that id
    auto& registry = upscaler_registry();
    std::lock_guard<std::mutex> lock(registry.mu);
    auto it = std::find_if(registry.entries.begin(), registry.entries.end(), [&](const UpscalerRegistration& e) { return ngx_same(e.owner, owner); });
    if (!callback) { if (it != registry.entries.end()) registry.entries.erase(it); return 0; }
    UpscalerRegistration entry{owner, callback, user, fraction};
    if (it != registry.entries.end()) *it = std::move(entry);
    else registry.entries.push_back(std::move(entry));
    return 0;
}

// The registration whose owner holds the upscale claim, copied so the callback runs without the registry lock.
static bool upscaler_claimed(UpscalerRegistration& out) {
    std::string owner;
    {
        auto& request = ngx_request();
        std::lock_guard<std::mutex> lock(request.mu);
        owner = request.owner;
    }
    if (owner.empty()) return false;
    auto& registry = upscaler_registry();
    std::lock_guard<std::mutex> lock(registry.mu);
    for (auto& entry : registry.entries)
        if (ngx_same(entry.owner, owner.c_str())) { out = entry; return true; }
    return false;
}

static std::optional<float> upscaler_external_fraction() {
    UpscalerRegistration entry;
    if (!upscaler_claimed(entry) || entry.fraction <= 0.f) return std::nullopt;
    return std::clamp(entry.fraction, .25f, 1.f);
}

void upscaler_apply_scale() {
    if (picture_enlarging() || ngx_active() || fsr_active()) return; // NGX and FSR keep precedence, as in upscaler_fraction
    if (auto fraction = upscaler_external_fraction()) render_fraction = *fraction;
}

static SevkUpscaleImage upscaler_image(VkImage image, VkImageView view, VkFormat format, uint32_t width, uint32_t height, VkImageAspectFlags aspect) {
    SevkUpscaleImage out{};
    out.image = reinterpret_cast<uint64_t>(image);
    out.view = reinterpret_cast<uint64_t>(view);
    out.format = static_cast<uint32_t>(format);
    out.width = width;
    out.height = height;
    out.aspect = static_cast<uint32_t>(aspect);
    return out;
}

struct UpscalerRuntime {
    uint32_t mv_source{};
    uint32_t in_w{}, in_h{}, out_w{}, out_h{};
    bool have_time{};
    std::chrono::steady_clock::time_point last_time{};
    uint64_t evaluations{}, failures{};
};
UpscalerRuntime external_upscale;

// Runs after ngx_from_tonemap (which clears upscale_ready) and before fsr_from_tonemap.
void upscaler_from_tonemap(VkCommandBuffer cmd) {
    if (display_state.upscale_ready || picture_enlarging() || ngx_active() || fsr_active()) return;
    UpscalerRegistration entry;
    if (!upscaler_claimed(entry)) return;
    auto* tone = post.after_tonemap;
    if (!cmd || !tone || !tone->image.view || !tone->image.handle || !tone->width || !tone->height || !world.gbuffer[3].view) return;
    uint32_t in_w = tone->width, in_h = tone->height;
    uint32_t out_w = std::max(1u, output_extent.width ? output_extent.width : extent.width);
    uint32_t out_h = std::max(1u, output_extent.height ? output_extent.height : extent.height);
    bool resized = display_state.width != out_w || display_state.height != out_h;
    display_state.color[0] = display_target(display_state.color[0], out_w, out_h);
    display_state.color[1] = display_target(display_state.color[1], out_w, out_h);
    if (resized) {
        display_state.ready = false;
        display_state.visited[0] = display_state.visited[1] = display_state.visited[2] = 0;
    }
    display_state.width = out_w;
    display_state.height = out_h;

    // Same inputs DLSS reads: Anomaly velocity when published, else renderer motion; reactive mask at render size.
    VkImageView mv_view = world.motion.view; VkImage mv_image = world.motion.handle;
    uint32_t mv_w = world.motion_w, mv_h = world.motion_h, mv_source = 1;
    VkImageView catalog_view{}; VkImage catalog_image{}; uint32_t catalog_w = 0, catalog_h = 0;
    if (guest_anomaly_velocity(catalog_view, catalog_image, catalog_w, catalog_h)) {
        mv_view = catalog_view; mv_image = catalog_image; mv_w = catalog_w; mv_h = catalog_h; mv_source = 2;
    }
    if (!mv_view || !mv_image || !mv_w || !mv_h) return;
    auto read_barrier = [&](VkImage image) {
        barrier(cmd, image, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
            VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,
            VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT | VK_ACCESS_2_SHADER_SAMPLED_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
            VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    };
    read_barrier(tone->image.handle);
    read_barrier(mv_image);

    SevkUpscaleEvaluate evaluate{};
    evaluate.size = sizeof(evaluate);
    evaluate.version = 1;
    evaluate.command_buffer = reinterpret_cast<uint64_t>(cmd);
    evaluate.instance = reinterpret_cast<uint64_t>(instance);
    evaluate.physical_device = reinterpret_cast<uint64_t>(physical);
    evaluate.device = reinterpret_cast<uint64_t>(device);
    evaluate.get_instance_proc_addr = reinterpret_cast<uint64_t>(vkGetInstanceProcAddr) /* volk: the loaded pointer, not the variable */;
    evaluate.get_device_proc_addr = reinterpret_cast<uint64_t>(vkGetDeviceProcAddr);
    VkFormat color_format = tone->format == VK_FORMAT_R16G16B16A16_SFLOAT ? VK_FORMAT_R16G16B16A16_SFLOAT : VK_FORMAT_R8G8B8A8_UNORM;
    evaluate.color = upscaler_image(tone->image.handle, tone->image.view, color_format, in_w, in_h, VK_IMAGE_ASPECT_COLOR_BIT);
    evaluate.depth = upscaler_image(world.gbuffer[3].handle, world.gbuffer[3].view, VK_FORMAT_D32_SFLOAT, in_w, in_h, VK_IMAGE_ASPECT_DEPTH_BIT);
    evaluate.motion = upscaler_image(mv_image, mv_view, VK_FORMAT_R16G16_SFLOAT, mv_w, mv_h, VK_IMAGE_ASPECT_COLOR_BIT);
    VkImageView reactive_view{}; VkImage reactive_image{}; uint32_t reactive_w = 0, reactive_h = 0;
    if (guest_catalog_view(kGuestCatalogReactiveMask, reactive_view, reactive_image, reactive_w, reactive_h) && reactive_w == in_w && reactive_h == in_h) {
        read_barrier(reactive_image);
        evaluate.reactive = upscaler_image(reactive_image, reactive_view, guest.images[kGuestCatalogReactiveMask].format, reactive_w, reactive_h, VK_IMAGE_ASPECT_COLOR_BIT);
    }
    uint32_t write = display_state.index & 1u;
    auto& dest = display_state.color[write];
    evaluate.output = upscaler_image(dest.handle, dest.view, VK_FORMAT_R16G16B16A16_SFLOAT, out_w, out_h, VK_IMAGE_ASPECT_COLOR_BIT);
    evaluate.jitter_x = jitter.pixel[0];
    evaluate.jitter_y = jitter.pixel[1];
    evaluate.motion_scale_x = float(in_w) / float(mv_w);
    evaluate.motion_scale_y = float(in_h) / float(mv_h);
    auto now = std::chrono::steady_clock::now();
    float seconds = external_upscale.have_time ? std::chrono::duration<float>(now - external_upscale.last_time).count() : 1.f / 60.f;
    external_upscale.last_time = now;
    external_upscale.have_time = true;
    evaluate.frame_seconds = std::clamp(seconds, 0.f, 1.f);
    bool source_changed = external_upscale.mv_source != 0 && external_upscale.mv_source != mv_source;
    bool sized = external_upscale.in_w != in_w || external_upscale.in_h != in_h || external_upscale.out_w != out_w || external_upscale.out_h != out_h;
    external_upscale.mv_source = mv_source;
    external_upscale.in_w = in_w; external_upscale.in_h = in_h; external_upscale.out_w = out_w; external_upscale.out_h = out_h;
    evaluate.reset = (!guest.frame.history_valid || source_changed || sized) ? 1u : 0u;
    evaluate.flags = (post.display_graded ? 1u : 0u) | 2u /* reversed depth */ | (mv_w == in_w && mv_h == in_h ? 4u : 0u);
    evaluate.frame_index = stats.submitted_frames;

    bool first = !display_state.visited[write];
    display_state.visited[write] = 1;
    barrier(cmd, dest.handle, first ? VK_IMAGE_LAYOUT_UNDEFINED : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_ASPECT_COLOR_BIT,
        first ? VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_TRANSFER_BIT,
        first ? 0 : VK_ACCESS_2_SHADER_SAMPLED_READ_BIT | VK_ACCESS_2_TRANSFER_READ_BIT,
        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_TRANSFER_BIT,
        VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT | VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT);
    int32_t result = -1;
    try { result = entry.callback(entry.user, &evaluate); }
    catch (...) { result = -1; }
    barrier(cmd, dest.handle, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT,
        VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT | VK_ACCESS_2_TRANSFER_READ_BIT);
    if (result != 0) {
        // The output may hold partial writes; mark it unvisited so the bilinear path treats it as fresh.
        display_state.visited[write] = 0;
        ++external_upscale.failures;
        return;
    }
    ++external_upscale.evaluations;
    display_state.upscale_view = dest.view;
    display_state.upscale_handle = dest.handle;
    display_state.upscale_w = out_w;
    display_state.upscale_h = out_h;
    display_state.upscale_ready = true;
}
