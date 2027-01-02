"""Offline Media3 tests with the Android SDK and the project's Gradle cache."""
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from zipfile import ZipFile

HERE = Path(__file__).resolve().parent
ANDROID = HERE.parents[1] / "Assets/Plugins/Android"
sys.dont_write_bytecode = True
sys.path.insert(0, str(HERE.parents[2] / "scripts"))
from export_services import recycle


def run(out):
    gradle = Path(os.getenv("GRADLE_USER_HOME", Path.home() / ".gradle"))
    cache = gradle / "caches/modules-2/files-2.1"
    sdk = Path(os.getenv("ANDROID_HOME") or os.environ["ANDROID_SDK_ROOT"])
    jars = [out, sdk / "platforms/android-35/android.jar"]
    config = (ANDROID / "ABPlayerMedia3~/media3.gradle").read_text(encoding="utf-8")
    version = re.search(r"media3Version = '([^']+)'", config)[1]
    for module in ("media3-exoplayer", "media3-common", "media3-datasource", "media3-decoder"):
        aar = next(cache.glob(f"androidx.media3/{module}/{version}/*/{module}-{version}.aar"))
        jar = out / (module + ".jar")
        with ZipFile(aar) as archive:
            jar.write_bytes(archive.read("classes.jar"))
        jars.append(jar)
    for module in ("com.squareup.okhttp3/okhttp/4.12.0", "com.squareup.okio/okio-jvm/3.6.0",
                   "org.jetbrains.kotlin/kotlin-stdlib/1.9.10", "com.google.guava/guava/33.3.1-android"):
        _, name, ver = module.split("/")
        jars.append(next(cache.glob(f"{module}/*/{name}-{ver}.jar")))
    # The SDK stubs throw outside Android. Keep the Media3 implementation intact.
    log = out / "Log.java"
    log.write_text("package android.util; public class Log {"
                   "public static int i(String tag, String msg) { return 0; }"
                   "public static int w(String tag, String msg) { return 0; }"
                   "public static int w(String tag, String msg, Throwable tr) { return 0; }}", encoding="utf-8")
    pair = out / "Pair.java"
    pair.write_text("package android.util; public class Pair<F, S> {"
                    "public final F first; public final S second;"
                    "public Pair(F first, S second) { this.first = first; this.second = second; }"
                    "public static <A, B> Pair<A, B> create(A a, B b) { return new Pair<>(a, b); }}", encoding="utf-8")
    uri = out / "Uri.java"
    uri.write_text(
        "package android.net; import java.net.URI; "
        "public abstract class Uri {"
        "  public static final Uri EMPTY = parse(\"\");"
        "  public abstract String getScheme();"
        "  public abstract String getHost();"
        "  public abstract String getAuthority();"
        "  public abstract String getPath();"
        "  public abstract int getPort();"
        "  public static Uri parse(final String s) {"
        "    return new Uri() {"
        "      private final String raw = s == null ? \"\" : s;"
        "      private final URI u = tryParse(raw);"
        "      private URI tryParse(String v) { try { return v.isEmpty() ? null : URI.create(v); } catch (Exception e) { return null; } }"
        "      @Override public String getScheme() { if (u != null) return u.getScheme(); int i = raw.indexOf(':'); return i > 0 ? raw.substring(0, i) : null; }"
        "      @Override public String getHost() { return u != null ? u.getHost() : null; }"
        "      @Override public String getAuthority() { return u != null ? u.getRawAuthority() : null; }"
        "      @Override public String getPath() { return u != null ? u.getPath() : null; }"
        "      @Override public int getPort() { return u != null ? u.getPort() : -1; }"
        "      @Override public String toString() { return raw; }"
        "      @Override public boolean equals(Object o) { return o instanceof Uri && raw.equals(o.toString()); }"
        "      @Override public int hashCode() { return raw.hashCode(); }"
        "    };"
        "  }"
        "}", encoding="utf-8")
    cp = os.pathsep.join(map(str, jars))
    tests = [HERE / "VodLoadControlTest.java", HERE / "LoadingTelemetryTest.java",
             HERE / "BilibiliMirrorTest.java", HERE / "CloudVideoRangeTest.java",
             HERE / "WebSnifferTest.java", HERE / "SmbDataSourceTest.java",
             HERE / "NativeAsrPipelineTest.java",
             HERE.parent / "BilibiliRange/BilibiliRangeTest.java",
             HERE.parent / "SpatialAudio/SpatialProcessorTest.java"]
    subprocess.run(["javac", "-encoding", "UTF-8", "-cp", cp, "-d", out, log, pair, uri,
                    ANDROID / "VodLoadControl.java", ANDROID / "BilibiliMirror.java", ANDROID / "WebSniffer.java",
                    ANDROID / "ExternalLaunchParser.java", ANDROID / "LoungeHttp.java",
                    ANDROID / "BilibiliRangeInterceptor.java", ANDROID / "CloudVideoRange.java",
                    ANDROID / "SmbProtocol.java", ANDROID / "SmbConnectionPool.java", ANDROID / "SmbDataSource.java",
                    ANDROID / "NativeAsrJni.java", ANDROID / "NativeAsrAudioDecoder.java",
                    ANDROID / "NativeAsrPipeline.java",
                    ANDROID / "SpatialDsp.java", ANDROID / "SpatialAudio.java", ANDROID / "SpatialAudioProcessor.java",
                    ANDROID / "FilmDynamics.java", ANDROID / "MusicSpectrumTap.java", ANDROID / "DecodeCapabilities.java",
                    *tests], check=True)
    for test in tests:
        subprocess.run(["java", "-ea", "-Xmx1g", "-cp", cp, "com.abplayer.xr." + test.stem],
                       check=True, timeout=60)


if __name__ == "__main__":
    work = Path(tempfile.mkdtemp(prefix="abplayer-vod-", dir=os.getenv("ABPLAYER_VERIFY_SCRATCH")))
    try:
        run(work)
    finally:
        recycle(work)
