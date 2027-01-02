package com.abplayer.xr;

import java.util.Collections;
import java.util.Map;

public class WebSnifferTest {
    public static void main(String[] args) {
        WebSniffer s = new WebSniffer();
        String dir = "https://cdn.example.org/";
        Map<String, String> empty = Collections.emptyMap();

        // Address normalization & bare BV recognition
        assert WebSniffer.address("example.org").equals("https://example.org/");
        assert WebSniffer.address("example.org:443/test").equals("https://example.org/test");
        assert WebSniffer.address("中文 电影").contains("bing.com/search?q=");
        assert WebSniffer.address("BV1xx411c7mD").equals("https://www.bilibili.com/video/BV1xx411c7mD");
        assert WebSniffer.address("BV1xx411c7mD?p=3").equals("https://www.bilibili.com/video/BV1xx411c7mD?p=3");
        assert WebSniffer.address("BV1xx411c7mD?p=1").equals("https://www.bilibili.com/video/BV1xx411c7mD");
        assert WebSniffer.address("https://m.bilibili.com").equals("https://www.bilibili.com/");
        String video = "/video/BV1xx411c7mD/?p=3&t=50&from=x%2Fy#reply";
        assert WebSniffer.address("m.bilibili.com" + video).equals("https://www.bilibili.com" + video);
        assert WebSniffer.address("https://m.bilibili.com/video/av170001").equals("https://www.bilibili.com/video/av170001");
        assert WebSniffer.address("https://m.bilibili.com/bangumi/play/ep123?p=3")
            .equals("https://www.bilibili.com/bangumi/play/ep123?p=3");
        for (String unchanged : new String[]{"https://m.bilibili.com/login", "https://m.bilibili.com/dynamic/123",
                "https://m.bilibili.com.evil.example/", "https://m.bilibili.com:9000/", "https://www.bilibili.com/",
                "https://example.org/?next=https://m.bilibili.com/"})
            assert WebSniffer.address(unchanged).equals(unchanged) : unchanged;

        // Bilibili URL recognition (desktop, mobile, query bvid, bangumi, av, host guard)
        WebSniffer.BiliTarget b1 = WebSniffer.bilibiliTarget("https://www.bilibili.com/video/BV1xx411c7mD/?p=2&vd_source=abc");
        assert b1 != null && b1.id.equals("BV1xx411c7mD") && b1.page == 2
            && b1.url.equals("https://www.bilibili.com/video/BV1xx411c7mD?p=2");
        WebSniffer.BiliTarget b2 = WebSniffer.bilibiliTarget("https://m.bilibili.com/video/BV1Ab4y1Z7kQ");
        assert b2 != null && b2.id.equals("BV1Ab4y1Z7kQ") && b2.page == 1
            && b2.url.equals("https://www.bilibili.com/video/BV1Ab4y1Z7kQ");
        WebSniffer.BiliTarget b3 = WebSniffer.bilibiliTarget("https://www.bilibili.com/list/watchlater?bvid=BV1Ab4y1Z7kQ&p=4");
        assert b3 != null && b3.id.equals("BV1Ab4y1Z7kQ") && b3.page == 4
            && b3.url.equals("https://www.bilibili.com/video/BV1Ab4y1Z7kQ?p=4");
        WebSniffer.BiliTarget b4 = WebSniffer.bilibiliTarget("https://www.bilibili.com/bangumi/play/ep123456?from=search");
        assert b4 != null && b4.id.equals("ep123456") && b4.url.equals("https://www.bilibili.com/bangumi/play/ep123456");
        WebSniffer.BiliTarget b5 = WebSniffer.bilibiliTarget("https://www.bilibili.com/video/av170001");
        assert b5 != null && b5.id.equals("av170001") && b5.url.equals("https://www.bilibili.com/video/av170001");
        assert WebSniffer.bilibiliTarget("https://www.bilibili.com/") == null;
        assert WebSniffer.bilibiliTarget("https://evil.example.com/video/BV1xx411c7mD") == null;
        assert WebSniffer.bilibiliTarget("https://notbilibili.com/video/BV1xx411c7mD") == null;

        // Title cleaning & Desktop UA
        assert WebSniffer.cleanBilibiliTitle("测试视频_哔哩哔哩_bilibili", "BV1xx411c7mD").equals("测试视频");
        assert WebSniffer.cleanBilibiliTitle("番剧第1集 - 哔哩哔哩", "ep1").equals("番剧第1集");
        assert WebSniffer.cleanBilibiliTitle("", "BV1xx411c7mD").equals("BV1xx411c7mD");
        String ua = WebSniffer.desktopUserAgent("Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/156.0.0.38 Mobile Safari/537.36");
        assert ua.contains("Windows NT 10.0; Win64; x64") && ua.contains("Chrome/156.0.0.38") && !ua.contains("Mobile");
        String fallbackUa = WebSniffer.desktopUserAgent("");
        assert fallbackUa.contains("Windows NT 10.0; Win64; x64") && fallbackUa.contains("Chrome/131.0.0.0");

        // Dangerous schemes & segment filtering
        for (String bad : new String[]{"javascript:alert(1)", "file:///x.mp4", "content://x/a.mp4",
                "https://test@example.org/a.mp4", "blob:https://example.org/123", "intent://xxx"}) {
            assert WebSniffer.address(bad).isEmpty() : bad;
            assert !s.observe(bad, "video/mp4", true, empty);
        }
        for (String skip : new String[]{"init.mp4", "seg-13.mp4", "track-chunk_2.mp4", "5.m4s", "3.ts", "page?next=x.mp4",
                "g0045xyz.p701.1.mp4", "clip.f321004.2.mp4", "preroll_ad.mp4", "video.mp4?range=0-1024", "video.mp4?bytestart=0"})
            assert !s.observe(dir + skip, "", false, empty) : skip;
        // Ad CDNs & Tencent Video ad URLs must be rejected
        for (String ad : new String[]{
                "https://adsmind.ugdtimg.com/ads_svp_video/12345.mp4",
                "https://v.gdt.qq.com/commercial/spot.mp4",
                "https://livew.l.qq.com/livemsg/spot.mp4",
                "https://pgdt.gtimg.cn/gdt/video.mp4",
                "https://apd-vlive.tc.qq.com/spot.mp4?oid=987654&vkey=abc",
                "https://cdn.example.org/ad/promo.mp4",
                "https://cdn.example.org/preroll/intro.mp4",
                "https://cupid.iqiyi.com/ad.mp4",
                "https://da.mgtv.com/spot.mp4",
                "https://pagead2.googlesyndication.com/clip.mp4"})
            assert !s.observe(ad, "", true, empty) : ad;
        // Non-extension HLS query format & normal video words containing 'ad' must still pass
        assert s.observe(dir + "playlist?format=m3u8", "", false, empty);
        assert s.observe(dir + "shadow_download.mp4", "", false, empty);
        s.clear();
        assert s.observe(dir + "preview.MP4?t=a+b%2Fc", "", false, empty);
        assert !s.observe(dir + "preview.MP4?t=a+b%2Fc#t=15", "", false, empty);
        assert s.observe(dir + "main.M3U8?t=a+b%2Fc", "", false, Map.of("User-Agent", "test",
                "Referer", "https://example.org/play?token=test", "Cookie", "private", "X-Access-Token", "private"));
        assert s.observe(dir + "a.mpd", "", false, empty);
        assert s.observe(dir + "video", "application/vnd.apple.mpegurl", true, empty);
        assert s.observe(dir + "movie", "", true, empty);
        assert s.ranked().size() == 5;
        WebSniffer.Video v = s.ranked().get(0);
        assert v.type.equals("HLS") && v.url.endsWith("?t=a+b%2Fc");
        assert v.headers.size() == 2 && v.headers.get("Referer").equals("https://example.org/play");
        assert s.ranked().get(1).type.equals("DASH") && s.ranked().get(2).type.equals("HLS");
        assert WebSniffer.sameOrigin(WebSniffer.http(dir), WebSniffer.http(dir + "a"));
        assert !WebSniffer.sameOrigin(WebSniffer.http(dir), WebSniffer.http("http://cdn.example.org/"));
        for (int i = 0; i < 60; ++i) s.observe(dir + i + ".mp4", "", false, empty);
        assert s.ranked().size() == 24 && s.find(v.id) == v;
        assert !s.observe(dir + "extra.mp4", "", true, empty);
        assert s.observe(dir + "late.m3u8", "", false, empty);
        assert s.ranked().size() == 24 && s.find(v.id) == v;
        s.clear();
        assert s.observe(dir + "new.mp4", "", false, empty);
        assert s.find(v.id) == null;
        System.out.println("WebSniffer OK");
    }
}
