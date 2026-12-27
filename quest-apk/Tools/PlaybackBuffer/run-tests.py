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
    for module in ("media3-exoplayer", "media3-common"):
        aar = next(cache.glob(f"androidx.media3/{module}/{version}/*/{module}-{version}.aar"))
        jar = out / (module + ".jar")
        with ZipFile(aar) as archive:
            jar.write_bytes(archive.read("classes.jar"))
        jars.append(jar)
    for module in ("com.squareup.okhttp3/okhttp/4.12.0", "com.squareup.okio/okio-jvm/3.6.0",
                   "org.jetbrains.kotlin/kotlin-stdlib/1.9.10", "com.google.guava/guava/33.3.1-android"):
        _, name, ver = module.split("/")
        jars.append(next(cache.glob(f"{module}/*/{name}-{ver}.jar")))
    # The SDK stub throws on log calls outside Android. Keep the Media3 implementation intact.
    log = out / "Log.java"
    log.write_text("package android.util; public class Log {"
                   "public static int i(String tag, String msg) { return 0; }}", encoding="utf-8")
    cp = os.pathsep.join(map(str, jars))
    tests = [HERE / "VodLoadControlTest.java", HERE / "BilibiliMirrorTest.java", HERE / "CloudVideoRangeTest.java",
             HERE / "WebSnifferTest.java", HERE.parent / "BilibiliRange/BilibiliRangeTest.java"]
    subprocess.run(["javac", "-encoding", "UTF-8", "-cp", cp, "-d", out, log,
                    ANDROID / "VodLoadControl.java", ANDROID / "BilibiliMirror.java", ANDROID / "WebSniffer.java",
                    ANDROID / "ExternalLaunchParser.java", ANDROID / "LoungeHttp.java",
                    ANDROID / "BilibiliRangeInterceptor.java", ANDROID / "CloudVideoRange.java", *tests], check=True)
    for test in tests:
        subprocess.run(["java", "-ea", "-Xmx1g", "-cp", cp, "com.abplayer.xr." + test.stem],
                       check=True, timeout=60)


if __name__ == "__main__":
    work = Path(tempfile.mkdtemp(prefix="abplayer-vod-", dir=os.getenv("ABPLAYER_VERIFY_SCRATCH")))
    try:
        run(work)
    finally:
        recycle(work)
