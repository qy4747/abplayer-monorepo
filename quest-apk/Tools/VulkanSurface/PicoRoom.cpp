// PICO-only OpenXR bridge. Use the application's own final passthrough layer
// and existing room scan. No camera capture, system scan launch or pose history.
#include <openxr/openxr.h>
#include <algorithm>
#include <atomic>
#include <cstring>
#include <cmath>
#include <vector>

#define ROOM_API extern "C" __attribute__((visibility("default")))

namespace {
std::atomic<PFN_xrGetInstanceProcAddr> getProc;
std::atomic<XrInstance> currentInstance{XR_NULL_HANDLE};
std::atomic<PFN_xrEndFrame> downstream;
std::atomic<XrSession> current;
std::atomic<XrTime> display;
std::atomic<bool> skipPausedRoom;
constexpr int hdrCapRgb10A2 = 1 << 0;
constexpr int hdrCapRgba16F = 1 << 1;
constexpr int hdrCapRec2020 = 1 << 2;
constexpr int hdrCapA2R10G10B10 = 1 << 3;
constexpr int hdrCapDisplayP3 = 1 << 4;
constexpr int hdrCapProbed = 1 << 8;
constexpr int64_t vkFormatA2R10G10B10Unorm = 58;
constexpr int64_t vkFormatA2B10G10R10Unorm = 64;
constexpr int64_t vkFormatR16G16B16A16Sfloat = 97;
std::atomic<int> hdrCaps{0};
std::atomic<int> colorSpaceMask{0};
std::atomic<int> nativeColorSpace{-1};

void probeHdrCaps(XrInstance inst, XrSession session) {
    if (!inst || !session) {
        hdrCaps.store(0);
        colorSpaceMask.store(0);
        nativeColorSpace.store(-1);
        return;
    }
    auto lookup = getProc.load();
    if (!lookup) {
        hdrCaps.store(0);
        colorSpaceMask.store(0);
        nativeColorSpace.store(-1);
        return;
    }
    int caps = 0;
    int csMask = 0;
    int nativeCs = -1;
    PFN_xrVoidFunction rawEnumFormats = nullptr;
    if (XR_SUCCEEDED(lookup(inst, "xrEnumerateSwapchainFormats", &rawEnumFormats)) && rawEnumFormats) {
        auto enumFormats = reinterpret_cast<PFN_xrEnumerateSwapchainFormats>(rawEnumFormats);
        uint32_t count = 0;
        if (XR_SUCCEEDED(enumFormats(session, 0, &count, nullptr))) {
            bool enumerated = false;
            if (count == 0) {
                enumerated = true;
            } else {
                std::vector<int64_t> formats;
                for (int attempt = 0; attempt < 3; ++attempt) {
                    formats.assign(count, 0);
                    uint32_t readCount = 0;
                    const XrResult r = enumFormats(session, count, &readCount, formats.data());
                    if (r == XR_ERROR_SIZE_INSUFFICIENT && readCount > count) {
                        count = readCount;
                        continue;
                    }
                    if (XR_SUCCEEDED(r)) {
                        const uint32_t limit = std::min(readCount, static_cast<uint32_t>(formats.size()));
                        for (uint32_t i = 0; i < limit; ++i) {
                            if (formats[i] == vkFormatA2B10G10R10Unorm) caps |= hdrCapRgb10A2;
                            else if (formats[i] == vkFormatR16G16B16A16Sfloat) caps |= hdrCapRgba16F;
                            else if (formats[i] == vkFormatA2R10G10B10Unorm) caps |= hdrCapA2R10G10B10;
                        }
                        enumerated = true;
                    }
                    break;
                }
            }
            if (enumerated) caps |= hdrCapProbed;
        }
    }
#if defined(XR_FB_color_space)
    PFN_xrVoidFunction rawGetSystem = nullptr;
    PFN_xrVoidFunction rawGetSystemProps = nullptr;
    if (XR_SUCCEEDED(lookup(inst, "xrGetSystem", &rawGetSystem)) && rawGetSystem &&
        XR_SUCCEEDED(lookup(inst, "xrGetSystemProperties", &rawGetSystemProps)) && rawGetSystemProps) {
        auto getSystem = reinterpret_cast<PFN_xrGetSystem>(rawGetSystem);
        auto getSystemProps = reinterpret_cast<PFN_xrGetSystemProperties>(rawGetSystemProps);
        XrSystemGetInfo sysInfo{XR_TYPE_SYSTEM_GET_INFO, nullptr, XR_FORM_FACTOR_HEAD_MOUNTED_DISPLAY};
        XrSystemId sysId = XR_NULL_SYSTEM_ID;
        if (XR_SUCCEEDED(getSystem(inst, &sysInfo, &sysId)) && sysId != XR_NULL_SYSTEM_ID) {
            XrSystemColorSpacePropertiesFB csProps{XR_TYPE_SYSTEM_COLOR_SPACE_PROPERTIES_FB, nullptr, XR_COLOR_SPACE_UNMANAGED_FB};
            XrSystemProperties sysProps{XR_TYPE_SYSTEM_PROPERTIES, &csProps};
            if (XR_SUCCEEDED(getSystemProps(inst, sysId, &sysProps))) {
                nativeCs = static_cast<int>(csProps.colorSpace);
                if (csProps.colorSpace == XR_COLOR_SPACE_P3_FB) caps |= hdrCapDisplayP3;
            }
        }
    }
    PFN_xrVoidFunction rawEnumColors = nullptr;
    if (XR_SUCCEEDED(lookup(inst, "xrEnumerateColorSpacesFB", &rawEnumColors)) && rawEnumColors) {
        auto enumColors = reinterpret_cast<PFN_xrEnumerateColorSpacesFB>(rawEnumColors);
        uint32_t count = 0;
        if (XR_SUCCEEDED(enumColors(session, 0, &count, nullptr)) && count > 0) {
            std::vector<XrColorSpaceFB> spaces;
            for (int attempt = 0; attempt < 3; ++attempt) {
                spaces.assign(count, XR_COLOR_SPACE_UNMANAGED_FB);
                uint32_t readCount = 0;
                const XrResult r = enumColors(session, count, &readCount, spaces.data());
                if (r == XR_ERROR_SIZE_INSUFFICIENT && readCount > count) {
                    count = readCount;
                    continue;
                }
                if (XR_SUCCEEDED(r)) {
                    const uint32_t limit = std::min(readCount, static_cast<uint32_t>(spaces.size()));
                    for (uint32_t i = 0; i < limit; ++i) {
                        const int v = static_cast<int>(spaces[i]);
                        if (v >= 0 && v < 16) csMask |= (1 << v);
                        if (spaces[i] == XR_COLOR_SPACE_REC2020_FB) caps |= hdrCapRec2020;
                        if (spaces[i] == XR_COLOR_SPACE_P3_FB) caps |= hdrCapDisplayP3;
                    }
                }
                break;
            }
        }
    }
#endif
    hdrCaps.store(caps);
    colorSpaceMask.store(csMask);
    nativeColorSpace.store(nativeCs);
}
// Unity's opaque environment blend mode and a projection's own texture
// alpha are independent. Only the latter must change for a video aperture.
enum VideoAlpha { Off, Waiting, Submitted, Rejected };
std::atomic<int> videoAlpha{Off};
std::atomic<int> tintState; // -1 rejected, 0 no layer, 1 observed, 2 KHR or 3 PICO submitted
constexpr int scaleBias=1, colourMatrix=2;
std::atomic<int> tintCaps;
std::atomic<bool> preferMatrix;
constexpr uint32_t white = (1u << 30) - 1;
std::atomic<uint32_t> rgb{white};

#if defined(ABPLAYER_FIELD_DEBUG)
// Count what reaches our OpenXR hook. The runtime may add its own layers
// downstream. Never enable tint, retain layer pointers or resubmit a frame.
struct FrameCounts { int empty, noRoom, oneRoom, multiRoom, unknown, failed, lastFailure, pausedRoomSkipped; };
static_assert(sizeof(FrameCounts) == 8 * sizeof(int32_t), "frame probe ABI");
std::atomic<bool> traceFrames;
std::atomic<int> emptyFrames, noRoom, oneRoom, multiRoom, unknownFrames, failedFrames, lastFailure;
std::atomic<int> pausedRoomSkipped;

void observeLayers(const XrFrameEndInfo* frame) {
    if (!frame->layerCount) { ++emptyFrames; return; }
    if (!frame->layers || frame->layerCount > 64) { ++unknownFrames; return; }
    unsigned rooms = 0;
    for (uint32_t i=0; i<frame->layerCount; ++i) {
        if (!frame->layers[i]) { ++unknownFrames; return; }
        rooms += frame->layers[i]->type == XR_TYPE_COMPOSITION_LAYER_PASSTHROUGH_FB;
    }
    if (!rooms) ++noRoom;
    else if (rooms == 1) ++oneRoom;
    else ++multiRoom;
}
#endif

// The Swan SDK still supplies a paused passthrough layer during VR playback.
// Only omit that single layer alongside a real eye projection. Preserve the
// relative order of UI/video and never modify the SDK-owned frame or array.
bool withoutPausedRoom(const XrFrameEndInfo& src, XrFrameEndInfo& dst,
                       const XrCompositionLayerBaseHeader* (&layers)[64]) {
    if (!src.layers || src.layerCount < 2 || src.layerCount > 64) return false;
    uint32_t count = 0;
    bool projection = false;
    for (uint32_t i=0; i<src.layerCount; ++i) {
        auto layer = src.layers[i];
        if (!layer) return false;
        if (layer->type == XR_TYPE_COMPOSITION_LAYER_PASSTHROUGH_FB) continue;
        projection |= layer->type == XR_TYPE_COMPOSITION_LAYER_PROJECTION;
        layers[count++] = layer;
    }
    if (!projection || count+1 != src.layerCount) return false;
    dst = src;
    dst.layerCount = count;
    dst.layers = layers;
    return true;
}

// The SDK owns both the array and layer chain. Preserve ordering, view
// subimages, passthrough and any extension data for this one xrEndFrame.
bool withVideoAlpha(const XrFrameEndInfo& src, XrFrameEndInfo& dst,
                    XrCompositionLayerProjection& copy,
                    const XrCompositionLayerBaseHeader* (&layers)[64]) {
    if (!src.layers || !src.layerCount || src.layerCount > 64) return false;
    int projection = -1;
    for (uint32_t i=0; i<src.layerCount; ++i) {
        if (!src.layers[i]) return false;
        if (src.layers[i]->type != XR_TYPE_COMPOSITION_LAYER_PROJECTION) continue;
        if (projection != -1) return false;
        projection = int(i);
    }
    if (projection < 0) return false;
    dst = src;
    const auto* eye = reinterpret_cast<const XrCompositionLayerProjection*>(src.layers[projection]);
    if (!(eye->layerFlags & XR_COMPOSITION_LAYER_BLEND_TEXTURE_SOURCE_ALPHA_BIT)) {
        copy = *eye;
        copy.layerFlags |= XR_COMPOSITION_LAYER_BLEND_TEXTURE_SOURCE_ALPHA_BIT;
        std::copy_n(src.layers,src.layerCount,layers);
        layers[projection] = reinterpret_cast<const XrCompositionLayerBaseHeader*>(&copy);
        dst.layers = layers;
    }
    return true;
}

XrResult XRAPI_CALL submit(XrSession session, const XrFrameEndInfo* frame) {
    auto end = downstream.load();
    if (!frame || !session || session != current.load()) return end(session,frame);
    display.store(frame->displayTime);
    const int caps=tintCaps.load();
    XrFrameEndInfo opaqueFrame;
    const XrCompositionLayerBaseHeader* visible[64];
    if (!caps && skipPausedRoom.load() && withoutPausedRoom(*frame,opaqueFrame,visible))
        frame = &opaqueFrame;
    if (!caps) {
#if defined(ABPLAYER_FIELD_DEBUG)
        const bool trace = traceFrames.load();
        if (trace && frame == &opaqueFrame) ++pausedRoomSkipped;
        if (trace) observeLayers(frame);
#endif
        int state = videoAlpha.load();
        XrFrameEndInfo blended;
        XrCompositionLayerProjection eyes;
        const XrCompositionLayerBaseHeader* layers[64];
        const bool modified = (state == Waiting || state == Submitted) &&
            withVideoAlpha(*frame,blended,eyes,layers);
        XrResult result = end(session,modified ? &blended : frame);
        if (modified && (XR_FAILED(result) || state == Waiting))
            videoAlpha.compare_exchange_strong(state, XR_FAILED(result) ? Rejected : Submitted);
        else if (!modified && state == Submitted && frame->layerCount)
            videoAlpha.compare_exchange_strong(state, Waiting);
#if defined(ABPLAYER_FIELD_DEBUG)
        if (trace && XR_FAILED(result)) { lastFailure.store(result); ++failedFrames; }
#endif
        return result;
    }
    if (!frame->layers || frame->layerCount > 64)
        return end(session,frame);

    // Compose with an existing scale if it is first. Skip an unknown chain
    // containing another scale rather than duplicating it or editing SDK memory.
    for (uint32_t i=0; i<frame->layerCount; ++i) {
        const auto* header = frame->layers[i];
        if (!header || header->type != XR_TYPE_COMPOSITION_LAYER_PASSTHROUGH_FB) continue;
        auto layer = *reinterpret_cast<const XrCompositionLayerPassthroughFB*>(header);
        XrCompositionLayerColorScaleBiasKHR style{
            XR_TYPE_COMPOSITION_LAYER_COLOR_SCALE_BIAS_KHR,layer.next,{1,1,1,1},{0,0,0,0}};
#if defined(XR_PICO_layer_color_matrix)
        XrLayerColorMatrixPICO matrix{XR_TYPE_LAYER_COLOR_MATRIX_PICO,layer.next,{}};
#endif
        auto p = static_cast<const XrBaseInStructure*>(layer.next);
        for (;p;p=p->next) {
#if defined(XR_PICO_layer_color_matrix)
            if (p->type==matrix.type) { tintState.store(0); return end(session,frame); }
#endif
            if (p->type != style.type) continue;
            if (p != layer.next) { tintState.store(0); return end(session,frame); }
            style = *reinterpret_cast<const XrCompositionLayerColorScaleBiasKHR*>(p);
        }
        uint32_t color = rgb.load();
        if (color == white) { tintState.store(1); return end(session,frame); }
        const float red=(color & 1023)/1023.f;
        const float green=((color >> 10) & 1023)/1023.f;
        const float blue=((color >> 20) & 1023)/1023.f;
        int used=scaleBias;
#if defined(XR_PICO_layer_color_matrix)
        if ((caps & colourMatrix) && (preferMatrix.load() || !(caps & scaleBias))) {
            matrix.matrix.m[0]=red;
            matrix.matrix.m[4]=green;
            matrix.matrix.m[8]=blue;
            layer.next = &matrix;
            used=colourMatrix;
        } else
#endif
        {
            style.colorScale.r *= red;
            style.colorScale.g *= green;
            style.colorScale.b *= blue;
            layer.next = &style;
        }
        const XrCompositionLayerBaseHeader* layers[64];
        std::copy_n(frame->layers,frame->layerCount,layers);
        layers[i] = reinterpret_cast<const XrCompositionLayerBaseHeader*>(&layer);
        XrFrameEndInfo styled = *frame;
        styled.layers = layers;
        XrResult r = end(session,&styled);
        // Submit at most once. Try the other extension on subsequent frames
        // or retain just the uniform brightness if neither is supported.
        if (XR_FAILED(r)) {
            const int remaining=tintCaps.fetch_and(~used) & ~used;
            tintState.store(remaining ? 1 : -1);
        } else tintState.store(used==scaleBias ? 2 : 3);
        return r;
    }
    if (frame->layerCount) tintState.store(0);
    return end(session,frame);
}

XrResult XRAPI_CALL resolve(XrInstance instance,const char* name,PFN_xrVoidFunction* proc) {
    if (instance) currentInstance.store(instance);
    auto r = getProc.load()(instance,name,proc);
    if (XR_SUCCEEDED(r) && proc && *proc && name && !std::strcmp(name,"xrEndFrame")) {
        auto end = reinterpret_cast<PFN_xrEndFrame>(*proc);
        if (end != submit) {
            downstream.store(end);
            *proc = reinterpret_cast<PFN_xrVoidFunction>(submit);
        }
    }
    return r;
}

// Match the blittable C# layout. The polygon has a separate bounded buffer.
struct Receiver {
    int kind;
    XrPosef pose;
    XrPosef box;
    XrExtent3Df extent;
};
static_assert(sizeof(Receiver)==72, "room receiver ABI");

#if defined(XR_PICO_scene_capture) && defined(XR_PICO_spatial_sensing)
struct Scan {
    PFN_xrCreateSenseDataProviderPICO create{};
    PFN_xrStartSenseDataProviderAsyncPICO start{};
    PFN_xrStartSenseDataProviderCompletePICO started{};
    PFN_xrQuerySenseDataAsyncPICO query{};
    PFN_xrQuerySenseDataCompletePICO queried{};
    PFN_xrGetQueriedSenseDataPICO list{};
    PFN_xrGetSpatialEntityComponentDataPICO get{};
    PFN_xrDestroySenseDataSnapshotPICO release{};
    PFN_xrStopSenseDataProviderPICO stop{};
    PFN_xrDestroySenseDataProviderPICO destroy{};
    PFN_xrPollFutureEXT poll{};
    PFN_xrCancelFutureEXT cancel{};
    XrInstance instance{};
    XrSenseDataProviderPICO provider{};
    XrSenseDataSnapshotPICO snapshot{};
    XrFutureEXT future{};
    bool running{};
    uint32_t count{};
    static constexpr uint32_t capacity=512;
    XrSpatialEntityStatePICO entities[capacity]{};

    template<class T> bool load(T& fn,const char* name) {
        PFN_xrVoidFunction addr{};
        if (XR_FAILED(getProc.load()(instance,name,&addr)) || !addr) return false;
        fn = reinterpret_cast<T>(addr);
        return true;
    }
    bool bind(XrInstance inst) {
        instance=inst;
        return inst && getProc.load() &&
            load(create,"xrCreateSenseDataProviderPICO") && load(start,"xrStartSenseDataProviderAsyncPICO") &&
            load(started,"xrStartSenseDataProviderCompletePICO") && load(query,"xrQuerySenseDataAsyncPICO") &&
            load(queried,"xrQuerySenseDataCompletePICO") && load(list,"xrGetQueriedSenseDataPICO") &&
            load(get,"xrGetSpatialEntityComponentDataPICO") && load(release,"xrDestroySenseDataSnapshotPICO") &&
            load(stop,"xrStopSenseDataProviderPICO") && load(destroy,"xrDestroySenseDataProviderPICO") &&
            load(poll,"xrPollFutureEXT") && load(cancel,"xrCancelFutureEXT");
    }
    void close() {
        if (future) {
            XrFutureCancelInfoEXT info{XR_TYPE_FUTURE_CANCEL_INFO_EXT,nullptr,future};
            cancel(instance,&info);
        }
        if (snapshot) release(snapshot);
        if (running) stop(provider);
        if (provider) destroy(provider);
        snapshot={}; provider={}; future={}; running=false; count=0;
    }
    // One nonblocking step per Unity update. Only called after Android grants
    // permission, on the same main thread as the OpenXR lifecycle callbacks.
    XrResult step(XrInstance inst,XrSession session,int& phase) {
        if (!session) return XR_ERROR_SESSION_NOT_RUNNING;
        if (!provider) {
            phase=1;
            if (!bind(inst)) return XR_ERROR_FUNCTION_UNSUPPORTED;
            XrSenseDataProviderCreateInfoSceneCapturePICO request{XR_TYPE_SENSE_DATA_PROVIDER_CREATE_INFO_SCENE_CAPTURE_PICO};
            phase=2;
            auto r = create(session,reinterpret_cast<XrSenseDataProviderCreateInfoBaseHeaderPICO*>(&request),&provider);
            if (XR_FAILED(r)) return r;
            phase=3;
            XrSenseDataProviderStartInfoPICO info{XR_TYPE_SENSE_DATA_PROVIDER_START_INFO_PICO,nullptr,provider};
            return start(session,&info,&future);
        }
        if (!snapshot) {
            phase=running ? 5 : 4;
            XrFuturePollInfoEXT info{XR_TYPE_FUTURE_POLL_INFO_EXT,nullptr,future};
            XrFuturePollResultEXT ready{XR_TYPE_FUTURE_POLL_RESULT_EXT};
            auto r = poll(instance,&info,&ready);
            if (XR_FAILED(r) || ready.state!=XR_FUTURE_STATE_READY_EXT) return r;
            if (!running) {
                XrSenseDataProviderStartCompletionPICO status{XR_TYPE_SENSE_DATA_PROVIDER_START_COMPLETION_PICO};
                r=started(session,future,&status);
                if (XR_FAILED(r)) return r;
                future={};
                if (XR_FAILED(status.futureResult)) return status.futureResult;
                running=true;
                // Ask for existing surfaces only. Never start an interactive capture.
                XrSemanticLabelPICO labels[]{XR_SEMANTIC_LABEL_WALL_PICO,XR_SEMANTIC_LABEL_FLOOR_PICO,
                    XR_SEMANTIC_LABEL_CEILING_PICO,XR_SEMANTIC_LABEL_TABLE_PICO,XR_SEMANTIC_LABEL_CABINET_PICO,
                    XR_SEMANTIC_LABEL_CHAIR_PICO,XR_SEMANTIC_LABEL_SOFA_PICO,XR_SEMANTIC_LABEL_BED_PICO,
                    XR_SEMANTIC_LABEL_SCREEN_PICO,XR_SEMANTIC_LABEL_DOOR_PICO,XR_SEMANTIC_LABEL_CURTAIN_PICO};
                XrSenseDataFilterSemanticPICO filter{XR_TYPE_SENSE_DATA_FILTER_SEMANTIC_PICO,nullptr,
                    uint32_t(sizeof(labels)/sizeof(labels[0])),labels};
                XrSenseDataQueryInfoPICO q{XR_TYPE_SENSE_DATA_QUERY_INFO_PICO,nullptr,
                    reinterpret_cast<XrSenseDataFilterBaseHeaderPICO*>(&filter)};
                phase=5;
                return query(provider,&q,&future);
            }
            XrSenseDataQueryCompletionPICO status{XR_TYPE_SENSE_DATA_QUERY_COMPLETION_PICO};
            r=queried(provider,future,&status);
            if (XR_FAILED(r)) return r;
            future={};
            if (XR_FAILED(status.futureResult)) return status.futureResult;
            snapshot=status.snapshot;
        }
        phase=6;
        XrQueriedSenseDataGetInfoPICO info{XR_TYPE_QUERIED_SENSE_DATA_GET_INFO_PICO,nullptr,snapshot};
        for (auto& e:entities) e={XR_TYPE_SPATIAL_ENTITY_STATE_PICO};
        XrQueriedSenseDataPICO items{XR_TYPE_QUERIED_SENSE_DATA_PICO,nullptr,capacity,0,entities};
        auto r=list(provider,&info,&items);
        if (XR_FAILED(r)) return r;
        if (items.spatialEntityCountOutput>capacity) return XR_ERROR_SIZE_INSUFFICIENT;
        count=items.spatialEntityCountOutput;
        phase=7;
        return XR_SUCCESS;
    }
    template<class A,class B> bool read(A info,B& data) {
        return XR_SUCCEEDED(get(snapshot,reinterpret_cast<XrSpatialEntityComponentGetInfoBaseHeaderPICO*>(&info),
                                      reinterpret_cast<XrSpatialEntityComponentDataBaseHeaderPICO*>(&data)));
    }
    int receiver(uint32_t index,XrSpace space,Receiver& out,XrVector2f* points,uint32_t size) {
        if (!snapshot || !space || !points || size<4 || index>=count) return 0;
        const auto id=entities[index].entity;
        XrSemanticLabelPICO labels[16]{};
        XrSpatialEntitySemanticDataPICO kind{XR_TYPE_SPATIAL_ENTITY_SEMANTIC_DATA_PICO,nullptr,16,0,labels};
        if (!read(XrSpatialEntitySemanticGetInfoPICO{XR_TYPE_SPATIAL_ENTITY_SEMANTIC_GET_INFO_PICO,nullptr,
                id,XR_SPATIAL_ENTITY_COMPONENT_TYPE_SEMANTIC_PICO},kind) || !kind.semanticCountOutput) return 0;
        XrSpatialEntityLocationDataPICO location{XR_TYPE_SPATIAL_ENTITY_LOCATION_DATA_PICO};
        if (!read(XrSpatialEntityLocationGetInfoPICO{XR_TYPE_SPATIAL_ENTITY_LOCATION_GET_INFO_PICO,nullptr,
                id,XR_SPATIAL_ENTITY_COMPONENT_TYPE_LOCATION_PICO,space,display.load()},location)) return 0;
        constexpr auto valid=XR_SPACE_LOCATION_POSITION_VALID_BIT|XR_SPACE_LOCATION_ORIENTATION_VALID_BIT;
        if ((location.location.locationFlags & valid)!=valid) return 0;
        out={}; out.kind=int(labels[0]); out.pose=location.location.pose;
        const bool panel=out.kind==XR_SEMANTIC_LABEL_SCREEN_PICO || out.kind==XR_SEMANTIC_LABEL_CURTAIN_PICO;
        if (panel || out.kind==XR_SEMANTIC_LABEL_BED_PICO ||
            out.kind==XR_SEMANTIC_LABEL_TABLE_PICO || out.kind==XR_SEMANTIC_LABEL_CABINET_PICO ||
            out.kind==XR_SEMANTIC_LABEL_CHAIR_PICO || out.kind==XR_SEMANTIC_LABEL_SOFA_PICO) {
            XrSpatialEntityBoundingBox3DDataPICO box{XR_TYPE_SPATIAL_ENTITY_BOUNDING_BOX_3D_DATA_PICO};
            if (read(XrSpatialEntityBoundingBox3DGetInfoPICO{XR_TYPE_SPATIAL_ENTITY_BOUNDING_BOX_3D_GET_INFO_PICO,
                    nullptr,id,XR_SPATIAL_ENTITY_COMPONENT_TYPE_BOUNDING_BOX_3D_PICO},box)) {
                out.box=box.boundingBox3D.center;
                out.extent=box.boundingBox3D.extents;
                return 1;
            }
            if (!panel) return 0;
        }
        if (panel || out.kind==XR_SEMANTIC_LABEL_DOOR_PICO || out.kind==XR_SEMANTIC_LABEL_WALL_PICO) {
            XrSpatialEntityBoundingBox2DDataPICO box{XR_TYPE_SPATIAL_ENTITY_BOUNDING_BOX_2D_DATA_PICO};
            if (!read(XrSpatialEntityBoundingBox2DGetInfoPICO{XR_TYPE_SPATIAL_ENTITY_BOUNDING_BOX_2D_GET_INFO_PICO,
                    nullptr,id,XR_SPATIAL_ENTITY_COMPONENT_TYPE_BOUNDING_BOX_2D_PICO},box)) return 0;
            auto c=box.boundingBox2D.offset;
            float x=box.boundingBox2D.extent.width*.5f,y=box.boundingBox2D.extent.height*.5f;
            if (panel) {
                out.box={{0,0,0,1},{c.x,c.y,0}};
                out.extent={2*x,2*y,.02f};
                return 1;
            }
            points[0]={c.x-x,c.y-y}; points[1]={c.x+x,c.y-y};
            points[2]={c.x+x,c.y+y}; points[3]={c.x-x,c.y+y};
            return 4;
        }
        if (out.kind!=XR_SEMANTIC_LABEL_FLOOR_PICO && out.kind!=XR_SEMANTIC_LABEL_CEILING_PICO) return 0;
        XrSpatialEntityPolygonDataPICO poly{XR_TYPE_SPATIAL_ENTITY_POLYGON_DATA_PICO,nullptr,size,0,points};
        if (!read(XrSpatialEntityPolygonGetInfoPICO{XR_TYPE_SPATIAL_ENTITY_POLYGON_GET_INFO_PICO,nullptr,
                id,XR_SPATIAL_ENTITY_COMPONENT_TYPE_POLYGON_PICO},poly) || poly.polygonCountOutput>size) return 0;
        return int(poly.polygonCountOutput);
    }
} scan;
#endif
}

ROOM_API PFN_xrGetInstanceProcAddr PicoRoomProc(PFN_xrGetInstanceProcAddr next) {
    if (!next || next==resolve) return next;
    getProc.store(next);
    return resolve;
}
#if defined(ABPLAYER_FIELD_DEBUG)
ROOM_API void PicoRoomFrameCounts(int enabled, FrameCounts* out) {
    if (!enabled) traceFrames.store(false);
    *out = {emptyFrames.exchange(0), noRoom.exchange(0), oneRoom.exchange(0), multiRoom.exchange(0),
            unknownFrames.exchange(0), failedFrames.exchange(0), lastFailure.load(), pausedRoomSkipped.exchange(0)};
    if (enabled) traceFrames.store(true);
}
#endif
ROOM_API void PicoRoomClose() {
#if defined(XR_PICO_scene_capture) && defined(XR_PICO_spatial_sensing)
    scan.close();
#endif
}
ROOM_API void PicoRoomSession(XrSession session,int enabled) {
    current.store({});
    skipPausedRoom.store(false);
    videoAlpha.store(Off);
    PicoRoomClose();
#if !defined(XR_PICO_layer_color_matrix)
    enabled &= scaleBias;
#endif
    tintCaps.store(enabled); preferMatrix.store(false);
    rgb.store(white); tintState.store(0); display.store(0);
    probeHdrCaps(currentInstance.load(), session);
    current.store(session);
}
ROOM_API int PicoRoomHdrCaps() { return hdrCaps.load(); }
ROOM_API int PicoRoomColorSpaceMask() { return colorSpaceMask.load(); }
ROOM_API int PicoRoomNativeColorSpace() { return nativeColorSpace.load(); }
ROOM_API int PicoRoomSetColorSpace(int cs) {
#if defined(XR_FB_color_space)
    auto inst = currentInstance.load();
    auto session = current.load();
    auto lookup = getProc.load();
    if (!inst || !session || !lookup) return XR_ERROR_SESSION_NOT_RUNNING;
    PFN_xrVoidFunction rawSet = nullptr;
    if (XR_FAILED(lookup(inst, "xrSetColorSpaceFB", &rawSet)) || !rawSet) return XR_ERROR_FUNCTION_UNSUPPORTED;
    auto setFn = reinterpret_cast<PFN_xrSetColorSpaceFB>(rawSet);
    return static_cast<int>(setFn(session, static_cast<XrColorSpaceFB>(cs)));
#else
    (void)cs;
    return XR_ERROR_FUNCTION_UNSUPPORTED;
#endif
}
ROOM_API void PicoRoomSkipPaused(int enabled) { skipPausedRoom.store(enabled!=0); }
// A rejection latches until the caller leaves the scene or disables the mode.
ROOM_API int PicoRoomVideoAlpha(int enabled) {
    if (!enabled) { videoAlpha.store(Off); return 0; }
    if (!current.load() || tintCaps.load()) return -1;
    int expected = Off;
    videoAlpha.compare_exchange_strong(expected, Waiting);
    const int state = videoAlpha.load();
    return state == Submitted ? 1 : state == Waiting ? 0 : -1;
}
ROOM_API void PicoRoomPreferMatrix(int enabled) { preferMatrix.store(enabled!=0); }
ROOM_API int PicoRoomTint(float r,float g,float b) {
    auto pack=[](float x){return uint32_t(std::clamp(x,0.f,1.f)*1023.f+.5f);};
    rgb.store(pack(r)|(pack(g)<<10)|(pack(b)<<20));
    return tintState.load();
}
ROOM_API int PicoRoomStep(XrInstance instance,int* phase,int* count) {
    *count=0; *phase=0;
#if defined(XR_PICO_scene_capture) && defined(XR_PICO_spatial_sensing)
    auto r=scan.step(instance,current.load(),*phase);
    *count=int(scan.count);
    return int(r);
#else
    (void)instance;
    return XR_ERROR_FUNCTION_UNSUPPORTED;
#endif
}
ROOM_API int PicoRoomReceiver(uint32_t i,XrSpace space,Receiver* out,XrVector2f* points,uint32_t capacity) {
#if defined(XR_PICO_scene_capture) && defined(XR_PICO_spatial_sensing)
    return out ? scan.receiver(i,space,*out,points,capacity) : 0;
#else
    (void)i; (void)space; (void)out; (void)points; (void)capacity;
    return 0;
#endif
}
