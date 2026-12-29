// Pictures other than the finished window image (se_vulkan.h, SevkPictureKind). WORLD is the window image before the HUD
// sprites. ENLARGED is the post-processed world image of a frame that renders above the output size
// (sevk_set_picture_scale), so it holds neither debug lines nor sprites.
struct PictureState { uint32_t kind{}, width{}, height{}, pixel_bytes{}; } picture;

// Above 1 while an enlarged picture is taken: it replaces the upscaler's fraction and pauses DLSS, FSR and registered
// upscalers, which cannot shrink. Process-wide like their requests.
static std::atomic<float>& picture_scale() { static std::atomic<float> scale{0.f}; return scale; }
static bool picture_enlarging() { return picture_scale().load(std::memory_order_acquire) > 0.f; }

// Device memory of one world pixel over every render-size target. Measured at 3360x1890 with SE-RT, Ray Reconstruction
// and the usual packs: 1.5 GB more than at 960x540, 265 bytes. Past the budget the driver pages, so this need not be exact.
static constexpr double picture_pixel_bytes = 280.0;

// The largest scale up to `wanted` whose targets fit the image limit and the free device memory; 0 when none above 1 does.
float picture_fit(float wanted) {
    if (!(wanted > 1.f)) return 0.f;
    const double width = sprite_w ? sprite_w : extent.width, height = sprite_h ? sprite_h : extent.height;
    if (width < 1 || height < 1) return 0.f;
    const VkPhysicalDeviceMemoryProperties* props{}; vmaGetMemoryProperties(allocator, &props);
    VmaBudget budgets[VK_MAX_MEMORY_HEAPS]{}; vmaGetHeapBudgets(allocator, budgets);
    double free_bytes = 0;
    for (uint32_t h = 0; h < props->memoryHeapCount; ++h)
        if (props->memoryHeaps[h].flags & VK_MEMORY_HEAP_DEVICE_LOCAL_BIT && budgets[h].budget > budgets[h].usage)
            free_bytes = std::max(free_bytes, double(budgets[h].budget - budgets[h].usage));
    VkPhysicalDeviceProperties device_properties{}; vkGetPhysicalDeviceProperties(physical, &device_properties);
    const double limit = std::min(16384u, device_properties.limits.maxImageDimension2D);
    auto fits = [&](double scale) {
        // The old targets are released only after the frames that used them, so nothing is subtracted for them.
        return width * scale <= limit && height * scale <= limit && width * height * scale * scale * picture_pixel_bytes <= free_bytes * 0.95;
    };
    if (fits(wanted)) return wanted;
    for (double scale = std::ceil(std::min<double>(wanted, limit) * 4) / 4 - .25; scale > 1.0; scale -= .25) if (fits(scale)) return float(scale);
    return 0.f;
}

// Outside a rendering scope. The image returns to the layout and access it came with.
void picture_copy(VkCommandBuffer cmd, VkImage image, VkImageLayout layout, uint32_t width, uint32_t height, uint32_t pixel_bytes) {
    wait(capture_completion);
    const uint64_t bytes = uint64_t(width) * height * pixel_bytes;
    if (capture.handle && capture.bytes != bytes) destroy_buffer(capture);
    if (!capture.handle) capture = make_buffer(bytes, VK_BUFFER_USAGE_TRANSFER_DST_BIT, true);
    picture.width = width; picture.height = height; picture.pixel_bytes = pixel_bytes;
    barrier(cmd, image, layout, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
        VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT, VK_ACCESS_2_MEMORY_WRITE_BIT, VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_READ_BIT);
    VkBufferImageCopy copy{}; copy.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}; copy.imageExtent = {width, height, 1};
    vkCmdCopyImageToBuffer(cmd, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, capture.handle, 1, &copy);
    barrier(cmd, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, layout, VK_IMAGE_ASPECT_COLOR_BIT,
        VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_READ_BIT, VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT, VK_ACCESS_2_MEMORY_READ_BIT | VK_ACCESS_2_MEMORY_WRITE_BIT);
    VkBufferMemoryBarrier2 host{VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2};
    host.srcStageMask = VK_PIPELINE_STAGE_2_TRANSFER_BIT; host.srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT;
    host.dstStageMask = VK_PIPELINE_STAGE_2_HOST_BIT; host.dstAccessMask = VK_ACCESS_2_HOST_READ_BIT;
    host.buffer = capture.handle; host.size = VK_WHOLE_SIZE; host.srcQueueFamilyIndex = host.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    VkDependencyInfo dependency{VK_STRUCTURE_TYPE_DEPENDENCY_INFO}; dependency.bufferMemoryBarrierCount = 1; dependency.pBufferMemoryBarriers = &host;
    vkCmdPipelineBarrier2(cmd, &dependency);
}

// The frame's enlarged world, after its post-processing. A frame without one leaves no picture: the caller falls back.
bool picture_copy_enlarged(VkCommandBuffer cmd, WorldSlot& slot) {
    if (!world.current().queued || !post.output || !post.output->image.handle) return false;
    render_billboards(cmd, slot, 4); // normally drawn over the window image at output size
    picture_copy(cmd, post.output->image.handle, post.output->layout, post.output->width, post.output->height, post.output->format == VK_FORMAT_R16G16B16A16_SFLOAT ? 8 : 4);
    return true;
}

// Tightly packed pixels of the last requested picture: RGBA8 with display encoding, or RGBA16F scRGB on an HDR display.
void picture_read(void* data, uint64_t bytes) {
    if (recording || !data || !capture_valid || bytes != uint64_t(picture.width) * picture.height * picture.pixel_bytes)
        throw std::runtime_error("picture readback requires a completed picture and an exact buffer");
    wait(capture_completion); check(vmaInvalidateAllocation(allocator, capture.memory, 0, capture.bytes), "invalidate picture");
    std::memcpy(data, capture.mapped, static_cast<size_t>(bytes)); capture_valid = false;
    if (picture.pixel_bytes != 4) return;
    auto* pixels = static_cast<uint8_t*>(data);
    const bool swap = picture.kind == SEVK_PICTURE_WORLD && (color_format == VK_FORMAT_B8G8R8A8_UNORM || color_format == VK_FORMAT_B8G8R8A8_SRGB);
    // FXAA keeps luma in the world image's alpha.
    for (uint64_t i = 0; i < bytes; i += 4) { if (swap) std::swap(pixels[i], pixels[i + 2]); pixels[i + 3] = 255; }
}
