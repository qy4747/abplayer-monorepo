// Host-only test against the same OpenXR types as the PICO APK. No headset.
#define ABPLAYER_FIELD_DEBUG 1
#include "../PicoRoom.cpp"
#include <cassert>
#include <cstdio>

namespace {
int frames{}, creations{}, stops{}, destroys{}, releases{}, cancelled{};
const XrCompositionLayerBaseHeader* video{};
const XrCompositionLayerPassthroughFB* original{};
bool expectTint{}, expectMatrix{}, reject{}, pending{}, empty{}, invalidPose{};
XrSession session=(XrSession)1;
XrInstance instance=(XrInstance)2;
XrSpace space=(XrSpace)3;

XrResult XRAPI_CALL finishPanorama(XrSession s,const XrFrameEndInfo* info) {
    assert(s==session && info && info->layerCount==2);
    assert(info->layers[0]->type==XR_TYPE_COMPOSITION_LAYER_PROJECTION && info->layers[1]==video);
    assert(info->displayTime==789 && info->environmentBlendMode==XR_ENVIRONMENT_BLEND_MODE_OPAQUE);
    ++frames;
    return reject ? XR_ERROR_LAYER_INVALID : XR_SUCCESS;
}

XrResult XRAPI_CALL finishScene(XrSession s,const XrFrameEndInfo* info) {
    assert(s==session && info && info->layerCount==3);
    assert(info->layers[0]==video && info->layers[2]->type==XR_TYPE_COMPOSITION_LAYER_QUAD);
    auto p=reinterpret_cast<const XrCompositionLayerProjection*>(info->layers[1]);
    assert(p->type==XR_TYPE_COMPOSITION_LAYER_PROJECTION && p->next==original->next);
    assert(p->layerFlags==(XR_COMPOSITION_LAYER_BLEND_TEXTURE_SOURCE_ALPHA_BIT |
                           XR_COMPOSITION_LAYER_CORRECT_CHROMATIC_ABERRATION_BIT));
    assert(p->viewCount==2 && p->space==space);
    assert(info->environmentBlendMode==XR_ENVIRONMENT_BLEND_MODE_OPAQUE && info->displayTime==789);
    ++frames;
    return reject ? XR_ERROR_LAYER_INVALID : XR_SUCCESS;
}

XrResult XRAPI_CALL finish(XrSession s,const XrFrameEndInfo* info) {
    assert(s==session && info && info->layerCount==2 && info->layers[1]==video);
    assert(info->displayTime==789);
    auto layer=reinterpret_cast<const XrCompositionLayerPassthroughFB*>(info->layers[0]);
#if defined(XR_PICO_layer_color_matrix)
    if (expectMatrix) {
        assert(layer!=original && layer->next!=original->next);
        auto style=static_cast<const XrLayerColorMatrixPICO*>(layer->next);
        assert(style && style->type==XR_TYPE_LAYER_COLOR_MATRIX_PICO && style->next==original->next);
        for (int j=0;j<9;j++)
            assert(std::abs(style->matrix.m[j]-(j==0 ? .5f : j==4 ? 1.f : 0.f)) < .001f);
    } else
#endif
    if (expectTint) {
        assert(layer!=original && layer->next!=original->next);
        auto style=static_cast<const XrCompositionLayerColorScaleBiasKHR*>(layer->next);
        assert(style && style->type==XR_TYPE_COMPOSITION_LAYER_COLOR_SCALE_BIAS_KHR);
        assert(std::abs(style->colorScale.r-.4)<.001 && style->colorScale.g==1);
        assert(style->colorScale.a==.8f && style->colorBias.g==.12f);
    } else assert(layer==original);
    ++frames;
    return reject ? XR_ERROR_LAYER_INVALID : XR_SUCCESS;
}
#if defined(XR_PICO_scene_capture) && defined(XR_PICO_spatial_sensing)
XrResult XRAPI_CALL make(XrSession s,XrSenseDataProviderCreateInfoBaseHeaderPICO* req,XrSenseDataProviderPICO* p) {
    assert(s==session && req->type==XR_TYPE_SENSE_DATA_PROVIDER_CREATE_INFO_SCENE_CAPTURE_PICO);
    *p=(XrSenseDataProviderPICO)4; ++creations; return XR_SUCCESS;
}
XrResult XRAPI_CALL begin(XrSession s,XrSenseDataProviderStartInfoPICO* req,XrFutureEXT* f) {
    assert(s==session && req->provider==(XrSenseDataProviderPICO)4);
    *f=(XrFutureEXT)5; return XR_SUCCESS;
}
XrResult XRAPI_CALL pollFuture(XrInstance i,const XrFuturePollInfoEXT* in,XrFuturePollResultEXT* r) {
    assert(i==instance && in->future);
    r->state=pending ? XR_FUTURE_STATE_PENDING_EXT : XR_FUTURE_STATE_READY_EXT; return XR_SUCCESS;
}
XrResult XRAPI_CALL cancelFuture(XrInstance,const XrFutureCancelInfoEXT*) { ++cancelled; return XR_SUCCESS; }
XrResult XRAPI_CALL started(XrSession,XrFutureEXT f,XrSenseDataProviderStartCompletionPICO* c) {
    assert(f==(XrFutureEXT)5); c->futureResult=XR_SUCCESS; return XR_SUCCESS;
}
XrResult XRAPI_CALL queryRoom(XrSenseDataProviderPICO,XrSenseDataQueryInfoPICO* q,XrFutureEXT* f) {
    auto filter=reinterpret_cast<XrSenseDataFilterSemanticPICO*>(q->filter);
    assert(filter && filter->semanticCount==11);
    assert(filter->semantics[7]==XR_SEMANTIC_LABEL_BED_PICO && filter->semantics[8]==XR_SEMANTIC_LABEL_SCREEN_PICO);
    assert(filter->semantics[9]==XR_SEMANTIC_LABEL_DOOR_PICO && filter->semantics[10]==XR_SEMANTIC_LABEL_CURTAIN_PICO);
    assert(filter->semantics[5]==XR_SEMANTIC_LABEL_CHAIR_PICO && filter->semantics[6]==XR_SEMANTIC_LABEL_SOFA_PICO);
    *f=(XrFutureEXT)6; return XR_SUCCESS;
}
XrResult XRAPI_CALL queried(XrSenseDataProviderPICO,XrFutureEXT f,XrSenseDataQueryCompletionPICO* c) {
    assert(f==(XrFutureEXT)6); c->futureResult=XR_SUCCESS; c->snapshot=(XrSenseDataSnapshotPICO)7; return XR_SUCCESS;
}
XrResult XRAPI_CALL list(XrSenseDataProviderPICO,XrQueriedSenseDataGetInfoPICO* get,XrQueriedSenseDataPICO* out) {
    assert(get->snapshot==(XrSenseDataSnapshotPICO)7 && out->spatialEntityCapacityInput>=6);
    out->spatialEntityCountOutput=empty ? 0:6;
    for (int i=0;i<6;i++) out->spatialEntities[i].entity=(XrSpatialEntityIdPICO)(uintptr_t)(i+1);
    return XR_SUCCESS;
}
XrResult XRAPI_CALL component(XrSenseDataSnapshotPICO s,XrSpatialEntityComponentGetInfoBaseHeaderPICO* in,
                            XrSpatialEntityComponentDataBaseHeaderPICO* out) {
    assert(s==(XrSenseDataSnapshotPICO)7);
    switch (in->type) {
    case XR_TYPE_SPATIAL_ENTITY_SEMANTIC_GET_INFO_PICO: {
        auto r=reinterpret_cast<XrSpatialEntitySemanticDataPICO*>(out);
        auto id=(uintptr_t)reinterpret_cast<XrSpatialEntitySemanticGetInfoPICO*>(in)->entity;
        r->semanticCountOutput=1; r->semanticLabels[0]=id==1 ? XR_SEMANTIC_LABEL_WALL_PICO :
            id==2 ? XR_SEMANTIC_LABEL_TABLE_PICO : id==4 ? XR_SEMANTIC_LABEL_BED_PICO :
            id==5 ? XR_SEMANTIC_LABEL_SCREEN_PICO : id==6 ? XR_SEMANTIC_LABEL_DOOR_PICO : XR_SEMANTIC_LABEL_FLOOR_PICO;
        break;
    }
    case XR_TYPE_SPATIAL_ENTITY_LOCATION_GET_INFO_PICO: {
        auto pose=reinterpret_cast<XrSpatialEntityLocationGetInfoPICO*>(in);
        assert(pose->baseSpace==space && pose->time==789);
        auto loc=reinterpret_cast<XrSpatialEntityLocationDataPICO*>(out);
        loc->location.locationFlags=invalidPose ? 0 : XR_SPACE_LOCATION_POSITION_VALID_BIT|XR_SPACE_LOCATION_ORIENTATION_VALID_BIT;
        loc->location.pose={{0,0,0,1},{0,0,-2}}; break;
    }
    case XR_TYPE_SPATIAL_ENTITY_BOUNDING_BOX_2D_GET_INFO_PICO:
        reinterpret_cast<XrSpatialEntityBoundingBox2DDataPICO*>(out)->boundingBox2D={{0,1},{6,4}}; break;
    case XR_TYPE_SPATIAL_ENTITY_BOUNDING_BOX_3D_GET_INFO_PICO:
        if ((uintptr_t)reinterpret_cast<XrSpatialEntityBoundingBox3DGetInfoPICO*>(in)->entity==5)
            return XR_ERROR_FEATURE_UNSUPPORTED;
        reinterpret_cast<XrSpatialEntityBoundingBox3DDataPICO*>(out)->boundingBox3D.extents={1,.8f,2}; break;
    case XR_TYPE_SPATIAL_ENTITY_POLYGON_GET_INFO_PICO: {
        auto poly=reinterpret_cast<XrSpatialEntityPolygonDataPICO*>(out);
        poly->polygonCountOutput=5; break;
    }
    default: assert(false);
    }
    return XR_SUCCESS;
}
XrResult XRAPI_CALL release(XrSenseDataSnapshotPICO) { ++releases;return XR_SUCCESS; }
XrResult XRAPI_CALL stop(XrSenseDataProviderPICO) { ++stops;return XR_SUCCESS; }
XrResult XRAPI_CALL destroy(XrSenseDataProviderPICO) { ++destroys;return XR_SUCCESS; }
#endif
static int enumFormatMode = 0; // 0=normal, 1=large(>64)+grow-retry, 2=second-call-fails
static int enumFormatFillCalls = 0;
XrResult XRAPI_CALL enumSwapchainFormats(XrSession s,uint32_t cap,uint32_t* outCount,int64_t* formats) {
    assert(s==session && outCount);
    if (enumFormatMode == 2) {
        *outCount = 3;
        if (!cap || !formats) return XR_SUCCESS;
        return XR_ERROR_RUNTIME_FAILURE;
    }
    if (enumFormatMode == 1) {
        if (!cap || !formats) {
            *outCount = 66;
            return XR_SUCCESS;
        }
        ++enumFormatFillCalls;
        if (cap < 70u) {
            *outCount = 70;
            return XR_ERROR_SIZE_INSUFFICIENT;
        }
        *outCount = 70;
        for (uint32_t i = 0; i < 68u; ++i) formats[i] = 43;
        formats[68] = 64;
        formats[69] = 97;
        return XR_SUCCESS;
    }
    static const int64_t supported[]{43, 64, 97};
    *outCount=3;
    if (!cap || !formats) return XR_SUCCESS;
    if (cap < 3u) return XR_ERROR_SIZE_INSUFFICIENT;
    for (uint32_t i=0;i<3u;++i) formats[i]=supported[i];
    return XR_SUCCESS;
}
#if defined(XR_FB_color_space)
static int enumColorMode = 0; // 0=normal, 1=large(>32)+grow-retry
static int setColorSpaceCalls = 0;
static XrColorSpaceFB lastSetColorSpace = XR_COLOR_SPACE_UNMANAGED_FB;
XrResult XRAPI_CALL getSystemMock(XrInstance, const XrSystemGetInfo*, XrSystemId* sysId) {
    *sysId = (XrSystemId)42;
    return XR_SUCCESS;
}
XrResult XRAPI_CALL getSystemPropsMock(XrInstance, XrSystemId sysId, XrSystemProperties* props) {
    assert(sysId == (XrSystemId)42 && props);
    if (props->next) {
        auto cs = reinterpret_cast<XrSystemColorSpacePropertiesFB*>(props->next);
        if (cs->type == XR_TYPE_SYSTEM_COLOR_SPACE_PROPERTIES_FB) {
            cs->colorSpace = XR_COLOR_SPACE_P3_FB;
        }
    }
    return XR_SUCCESS;
}
XrResult XRAPI_CALL setColorSpaceMock(XrSession s, XrColorSpaceFB cs) {
    assert(s == session);
    ++setColorSpaceCalls;
    lastSetColorSpace = cs;
    return XR_SUCCESS;
}
XrResult XRAPI_CALL enumColorSpaces(XrSession s,uint32_t cap,uint32_t* outCount,XrColorSpaceFB* spaces) {
    assert(s==session && outCount);
    if (enumColorMode == 1) {
        if (!cap || !spaces) {
            *outCount = 34;
            return XR_SUCCESS;
        }
        if (cap < 38u) {
            *outCount = 38;
            return XR_ERROR_SIZE_INSUFFICIENT;
        }
        *outCount = 38;
        for (uint32_t i = 0; i < 36u; ++i) spaces[i] = XR_COLOR_SPACE_REC709_FB;
        spaces[36] = XR_COLOR_SPACE_P3_FB;
        spaces[37] = XR_COLOR_SPACE_REC2020_FB;
        return XR_SUCCESS;
    }
    static const XrColorSpaceFB supported[]{XR_COLOR_SPACE_REC709_FB, XR_COLOR_SPACE_REC2020_FB, XR_COLOR_SPACE_P3_FB};
    *outCount=3;
    if (!cap || !spaces) return XR_SUCCESS;
    if (cap < 3u) return XR_ERROR_SIZE_INSUFFICIENT;
    for (uint32_t i=0;i<3u;++i) spaces[i]=supported[i];
    return XR_SUCCESS;
}
#endif
XrResult XRAPI_CALL lookup(XrInstance,const char* name,PFN_xrVoidFunction* out) {
#define ENTRY(n,f) if (!std::strcmp(name,#n)) { *out=reinterpret_cast<PFN_xrVoidFunction>(static_cast<PFN_##n>(f)); return XR_SUCCESS; }
    ENTRY(xrEndFrame,finish)
    ENTRY(xrEnumerateSwapchainFormats,enumSwapchainFormats)
#if defined(XR_FB_color_space)
    ENTRY(xrGetSystem,getSystemMock)
    ENTRY(xrGetSystemProperties,getSystemPropsMock)
    ENTRY(xrEnumerateColorSpacesFB,enumColorSpaces)
    ENTRY(xrSetColorSpaceFB,setColorSpaceMock)
#endif
#if defined(XR_PICO_scene_capture) && defined(XR_PICO_spatial_sensing)
    ENTRY(xrCreateSenseDataProviderPICO,make)
    ENTRY(xrStartSenseDataProviderAsyncPICO,begin)
    ENTRY(xrStartSenseDataProviderCompletePICO,started)
    ENTRY(xrQuerySenseDataAsyncPICO,queryRoom)
    ENTRY(xrQuerySenseDataCompletePICO,queried)
    ENTRY(xrGetQueriedSenseDataPICO,list)
    ENTRY(xrGetSpatialEntityComponentDataPICO,component)
    ENTRY(xrDestroySenseDataSnapshotPICO,release)
    ENTRY(xrStopSenseDataProviderPICO,stop)
    ENTRY(xrDestroySenseDataProviderPICO,destroy)
    ENTRY(xrPollFutureEXT,pollFuture)
    ENTRY(xrCancelFutureEXT,cancelFuture)
#endif
    return XR_ERROR_FUNCTION_UNSUPPORTED;
}
}

int main() {
    auto proc=PicoRoomProc(lookup);
    PFN_xrVoidFunction raw{};
    assert(proc(instance,"xrEndFrame",&raw)==XR_SUCCESS);
    auto end=reinterpret_cast<PFN_xrEndFrame>(raw);
    PicoRoomSession(session,1);
    const int expectedHdrCaps = hdrCapProbed | hdrCapRgb10A2 | hdrCapRgba16F
#if defined(XR_FB_color_space)
        | hdrCapRec2020 | hdrCapDisplayP3
#endif
        ;
    assert(PicoRoomHdrCaps()==expectedHdrCaps);
#if defined(XR_FB_color_space)
    assert(PicoRoomNativeColorSpace() == static_cast<int>(XR_COLOR_SPACE_P3_FB));
    assert((PicoRoomColorSpaceMask() & (1 << XR_COLOR_SPACE_P3_FB)) != 0);
    assert((PicoRoomColorSpaceMask() & (1 << XR_COLOR_SPACE_REC2020_FB)) != 0);
    assert((PicoRoomColorSpaceMask() & (1 << XR_COLOR_SPACE_REC709_FB)) != 0);
    assert(PicoRoomSetColorSpace(static_cast<int>(XR_COLOR_SPACE_P3_FB)) == XR_SUCCESS);
    assert(setColorSpaceCalls == 1 && lastSetColorSpace == XR_COLOR_SPACE_P3_FB);
#endif
    // Verify dynamic OpenXR two-call enumeration (>64 formats + XR_ERROR_SIZE_INSUFFICIENT retry)
    enumFormatMode = 1;
    enumFormatFillCalls = 0;
#if defined(XR_FB_color_space)
    enumColorMode = 1;
#endif
    PicoRoomSession(session,1);
    assert(enumFormatFillCalls == 2);
    assert(PicoRoomHdrCaps()==expectedHdrCaps);
    // Verify failed second enumeration does NOT set hdrCapProbed
    enumFormatMode = 2;
#if defined(XR_FB_color_space)
    enumColorMode = 0;
#endif
    PicoRoomSession(session,1);
    assert((PicoRoomHdrCaps() & hdrCapProbed) == 0);
    assert((PicoRoomHdrCaps() & (hdrCapRgb10A2 | hdrCapRgba16F)) == 0);
    enumFormatMode = 0;
    PicoRoomSession(session,1);
    assert(PicoRoomHdrCaps()==expectedHdrCaps);
    XrCompositionLayerColorScaleBiasKHR style{XR_TYPE_COMPOSITION_LAYER_COLOR_SCALE_BIAS_KHR,nullptr,
        {.8f,1,1,.8f},{0,.12f,0,0}};
    XrCompositionLayerPassthroughFB room{XR_TYPE_COMPOSITION_LAYER_PASSTHROUGH_FB,&style};
    XrCompositionLayerQuad movie{XR_TYPE_COMPOSITION_LAYER_QUAD};
    video=reinterpret_cast<const XrCompositionLayerBaseHeader*>(&movie); original=&room;
    const XrCompositionLayerBaseHeader* layers[]{reinterpret_cast<const XrCompositionLayerBaseHeader*>(&room),video};
    XrFrameEndInfo frame{XR_TYPE_FRAME_END_INFO,nullptr,789,XR_ENVIRONMENT_BLEND_MODE_OPAQUE,2,layers};
    // Exercise the shipping disconnected tint path, including a rejected frame.
    PicoRoomSession(session,0);
    FrameCounts counts{};
    PicoRoomFrameCounts(1,&counts);
    assert(end(session,&frame)==XR_SUCCESS);
    reject=true;
    assert(end(session,&frame)==XR_ERROR_LAYER_INVALID);
    reject=false;
    auto probe = frame;
    probe.layerCount=0; observeLayers(&probe);
    probe.layerCount=1; probe.layers=layers+1; observeLayers(&probe);
    const XrCompositionLayerBaseHeader* two[]{layers[0],layers[0]};
    probe.layerCount=2; probe.layers=two; observeLayers(&probe);
    probe.layers=nullptr; observeLayers(&probe);
    PicoRoomFrameCounts(0,&counts);
    assert(frames==2 && counts.oneRoom==2 && counts.empty==1 && counts.noRoom==1 &&
        counts.multiRoom==1 && counts.unknown==1 && counts.failed==1 && counts.lastFailure==XR_ERROR_LAYER_INVALID);
    assert(end(session,&frame)==XR_SUCCESS);
    PicoRoomFrameCounts(0,&counts);
    assert(counts.oneRoom==0 && counts.failed==0 && frames==3);
    // A paused passthrough may sit between the eye image and the controls.
    // Preserve the SDK's array, forward each frame once, and reset on exit.
    XrCompositionLayerProjection eyes{XR_TYPE_COMPOSITION_LAYER_PROJECTION};
    auto eye=reinterpret_cast<const XrCompositionLayerBaseHeader*>(&eyes);
    const XrCompositionLayerBaseHeader* panoLayers[]{eye,layers[0],video};
    auto pano=frame;
    pano.layers=panoLayers; pano.layerCount=3;
    PicoRoomSkipPaused(1);
    assert(end(session,&frame)==XR_SUCCESS && frames==4); // no projection
    downstream.store(finishPanorama);
    PicoRoomFrameCounts(1,&counts);
    assert(end(session,&pano)==XR_SUCCESS && frames==5);
    assert(pano.layers==panoLayers && panoLayers[1]==layers[0] && pano.layerCount==3);
    reject=true;
    assert(end(session,&pano)==XR_ERROR_LAYER_INVALID && frames==6);
    reject=false;
    PicoRoomFrameCounts(0,&counts);
    assert(counts.pausedRoomSkipped==2 && counts.noRoom==2 && counts.failed==1);
    const XrCompositionLayerBaseHeader* kept[64];
    const XrCompositionLayerBaseHeader* invalid[]{eye,nullptr,video};
    const XrCompositionLayerBaseHeader* multiple[]{eye,layers[0],layers[0]};
    probe=pano; probe.layers=invalid;
    XrFrameEndInfo filtered{};
    // A virtual room with an in-eye movie may have no separate video quad.
    const XrCompositionLayerBaseHeader* venue[]{layers[0],eye};
    auto scene = frame;
    scene.layers=venue; scene.layerCount=2;
    assert(withoutPausedRoom(scene,filtered,kept));
    assert(filtered.layerCount==1 && filtered.layers[0]==eye && filtered.displayTime==scene.displayTime);
    assert(venue[0]==layers[0] && scene.layerCount==2 && scene.layers==venue);
    const XrCompositionLayerBaseHeader* visible[]{eye,video};
    scene.layers=visible;
    assert(!withoutPausedRoom(scene,filtered,kept));
    assert(!withoutPausedRoom(probe,filtered,kept));
    probe.layers=multiple; assert(!withoutPausedRoom(probe,filtered,kept));
    probe.layerCount=65; assert(!withoutPausedRoom(probe,filtered,kept));
    // Real headset order: video below eyes, UI above. Dropping the paused
    // camera and enabling projection alpha must compose without editing either input.
    XrCompositionLayerQuad ui{XR_TYPE_COMPOSITION_LAYER_QUAD};
    auto chrome=reinterpret_cast<const XrCompositionLayerBaseHeader*>(&ui);
    const XrCompositionLayerBaseHeader* stacked[]{video,layers[0],eye,chrome};
    eyes.next=&style; eyes.space=space; eyes.viewCount=2;
    eyes.layerFlags=XR_COMPOSITION_LAYER_CORRECT_CHROMATIC_ABERRATION_BIT;
    scene.layers=stacked; scene.layerCount=4;
    XrCompositionLayerProjection copy{};
    assert(!withVideoAlpha(probe,filtered,copy,kept));
    probe.layerCount=3; probe.layers=invalid;
    assert(!withVideoAlpha(probe,filtered,copy,kept));
    const XrCompositionLayerBaseHeader* duplicate[]{eye,eye,chrome};
    probe.layers=duplicate;
    assert(!withVideoAlpha(probe,filtered,copy,kept));
    assert(!withVideoAlpha(frame,filtered,copy,kept));
    assert(PicoRoomVideoAlpha(1)==0);
    downstream.store(finishScene);
    const int beforeScene=frames;
    assert(end(session,&scene)==XR_SUCCESS && PicoRoomVideoAlpha(1)==1);
    assert(eyes.layerFlags==XR_COMPOSITION_LAYER_CORRECT_CHROMATIC_ABERRATION_BIT);
    assert(scene.layers==stacked && stacked[2]==eye && scene.layerCount==4);
    eyes.layerFlags |= XR_COMPOSITION_LAYER_BLEND_TEXTURE_SOURCE_ALPHA_BIT;
    assert(withVideoAlpha(scene,filtered,copy,kept) && filtered.layers==stacked);
    reject=true;
    assert(end(session,&scene)==XR_ERROR_LAYER_INVALID && PicoRoomVideoAlpha(1)==-1);
    assert(PicoRoomVideoAlpha(1)==-1 && frames==beforeScene+2);
    reject=false;
    assert(PicoRoomVideoAlpha(0)==0 && PicoRoomVideoAlpha(1)==0);
    PicoRoomSession(session,0);
    assert(videoAlpha.load()==Off);
    downstream.store(finish);
    PicoRoomSkipPaused(0);
    assert(!skipPausedRoom.load() && end(session,&frame)==XR_SUCCESS);
    PicoRoomSkipPaused(1);
    PicoRoomSession(session,0);
    assert(!skipPausedRoom.load() && end(session,&frame)==XR_SUCCESS);
    frames=0;
    PicoRoomSession(session,1);
    assert(end(session,&frame)==XR_SUCCESS && creations==0);
    assert(PicoRoomTint(.5f,1,0)==1); expectTint=true;
    assert(end(session,&frame)==XR_SUCCESS && PicoRoomTint(.5f,1,0)==2);
    assert(style.colorScale.r==.8f && room.next==&style && frame.layers==layers);
    reject=true;
    assert(end(session,&frame)==XR_ERROR_LAYER_INVALID && frames==3);
    reject=expectTint=false;
    assert(end(session,&frame)==XR_SUCCESS && PicoRoomTint(.5f,1,0)==-1);
#if defined(XR_PICO_layer_color_matrix)
    PicoRoomSession(session,3);
    PicoRoomPreferMatrix(1);
    assert(PicoRoomTint(.5f,1,0)==0);
    expectMatrix=true;
    assert(end(session,&frame)==XR_SUCCESS && PicoRoomTint(.5f,1,0)==3);
    assert(room.next==&style && style.colorScale.r==.8f && frame.layers==layers);
    reject=true;
    assert(end(session,&frame)==XR_ERROR_LAYER_INVALID && frames==6);
    reject=expectMatrix=false;
    expectTint=true;
    assert(end(session,&frame)==XR_SUCCESS && PicoRoomTint(1,1,1)==2);
    expectTint=false;
    assert(end(session,&frame)==XR_SUCCESS && PicoRoomTint(1,1,1)==1);
#endif
    int phase=0,count=0;
#if defined(XR_PICO_scene_capture) && defined(XR_PICO_spatial_sensing)
    auto step=[&]{assert(PicoRoomStep(instance,&phase,&count)==XR_SUCCESS);};
    step(); assert(phase==3 && count==0);
    pending=true; step(); assert(phase==4);
    pending=false; step(); assert(phase==5); step(); assert(phase==7 && count==6);
    Receiver data{}; XrVector2f points[6]{};
    assert(PicoRoomReceiver(0,space,&data,points,6)==4 && points[0].x==-3 && points[2].y==3 && data.pose.position.z==-2);
    assert(PicoRoomReceiver(1,space,&data,points,6)==1 && data.extent.depth==2);
    assert(PicoRoomReceiver(2,space,&data,points,4)==0 && PicoRoomReceiver(2,space,&data,points,6)==5);
    assert(PicoRoomReceiver(3,space,&data,points,6)==1 && data.kind==XR_SEMANTIC_LABEL_BED_PICO);
    assert(PicoRoomReceiver(4,space,&data,points,6)==1 && data.box.position.y==1 && data.extent.depth==.02f);
    assert(PicoRoomReceiver(5,space,&data,points,6)==4 && data.kind==XR_SEMANTIC_LABEL_DOOR_PICO);
    invalidPose=true;
    assert(PicoRoomReceiver(0,space,&data,points,6)==0);
    PicoRoomClose(); PicoRoomClose();
    assert(releases==1 && stops==1 && destroys==1 && cancelled==0);
    empty=true; step(); step(); step(); assert(phase==7 && count==0); PicoRoomClose();
    step(); PicoRoomSession({},0);
    assert(destroys==3 && stops==2 && releases==2 && cancelled==1);
#else
    assert(PicoRoomStep(instance,&phase,&count)==XR_ERROR_FUNCTION_UNSUPPORTED && !count && !phase);
#endif
    PicoRoomSession(session,0);
    const int before=frames;
    PicoRoomTint(0,1,.3f); assert(end(session,&frame)==XR_SUCCESS && frames==before+1);
    PicoRoomSession({},0);
    assert(PicoRoomHdrCaps()==0);
    puts("PICO room: passthrough-only tint, fallback, scene lifecycle, HDR caps probe passed");
}
