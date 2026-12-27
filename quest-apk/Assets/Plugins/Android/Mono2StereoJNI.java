package com.ss.android.spatial.videoplayer.mono2stereo;

import android.hardware.HardwareBuffer;
import android.view.Surface;

/**
 * Native JNI binding for the PICO Space Pro (B3110) system Mono2Stereo pipeline.
 *
 * Package, class, callback interface, and method names/signatures MUST stay byte-for-byte
 * compatible with the native symbol table in libmono2stereo_jni.so
 * (Java_com_ss_android_spatial_videoplayer_mono2stereo_Mono2StereoJNI_*).
 */
public final class Mono2StereoJNI {
    public interface ProcessCallback {
        void onProcessResult(int frameIdx, byte[] resultData);
    }

    public interface TrackerCallback {
        void onTrackerEvent(String eventName, String eventData);
    }

    static {
        System.loadLibrary("mono2stereo_jni");
        System.loadLibrary("mono2stereo_module");
    }

    public native int tryStartMono2StereoPipeline(
        String configPath,
        String adspLibPath,
        String inferencePath
    );

    public native int stopMono2StereoPipeline(boolean release_model);

    public native int procMono2StereoPipeline(
        int frameIdx,
        byte[] imgData,
        int width,
        int height,
        float mode,
        int seek,
        int min_idx,
        float frame_rate,
        HardwareBuffer javaHardwareBuffer,
        HardwareBuffer javaHardwareBufferOut,
        String frameMetadataJson
    );

    public native void setProcessCallback(ProcessCallback callback);

    public native void procMono2StereoTracker(TrackerCallback callback);

    public native int sendNotificationMessage(
        String action,
        int id,
        String value1,
        int value2,
        String ext
    );

    public native int threadSafeResetQueue(int reset_type);

    public native int setStringOption(String key, String value);

    public native long createBlit2Surface(Surface surface, int targetWidth, int targetHeight);

    public native int destroyBlit2Surface(long handle);

    public native int renderBlit2Surface(
        long handle,
        HardwareBuffer leftBuffer,
        HardwareBuffer rightBuffer,
        int viewportWidth,
        int viewportHeight,
        boolean sbs,
        String frameMetadataJson
    );

    public native int setupSurface(Surface surface, int targetWidth, int targetHeight);
}
