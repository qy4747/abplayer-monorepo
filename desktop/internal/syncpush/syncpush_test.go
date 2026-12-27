package syncpush

import (
	"bytes"
	"context"
	"crypto/md5"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"strings"
	"testing"
	"time"
)

func TestCookieParsingAndFormatting(t *testing.T) {
	netscape := "# Netscape\n#HttpOnly_.bilibili.com\tTRUE\t/\tTRUE\t1999999999\tSESSDATA\tabc,def\n.bilibili.com\tTRUE\t/\tTRUE\t1999999999\tbili_jct\tjct123\n.evil-bilibili.com\tTRUE\t/\tTRUE\t1999999999\tfake\tbad\n"
	jar := ParseCookieInput(netscape)
	if jar["SESSDATA"] != "abc%2Cdef" || jar["bili_jct"] != "jct123" || jar["fake"] != "" {
		t.Fatalf("unexpected jar: %+v", jar)
	}
	hdr := BuildCookieHeader(jar)
	if !strings.Contains(hdr, "SESSDATA=abc%2Cdef") || !strings.Contains(hdr, "bili_jct=jct123") {
		t.Fatalf("unexpected header: %q", hdr)
	}
	outTxt := ToNetscapeTxt(map[string]string{"SESSDATA": "raw,comma", "bili_jct": "jct123"})
	if !strings.Contains(outTxt, "SESSDATA\traw%2Ccomma") || !strings.Contains(outTxt, "bili_jct") {
		t.Fatalf("unexpected netscape export: %q", outTxt)
	}
}

func TestEphemeralPairingSingleUseAndAck(t *testing.T) {
	sess, err := StartPairing("127.0.0.1", "127.0.0.1", ConfigPayload{
		DesktopID: "550e8400-e29b-41d4-a716-446655440000", DesktopName: "Test PC",
		AvmOrigin:      "http://10.0.0.2:8770",
		AvmToken:       "ephemeral-tok",
		SpatialOrigin:  "http://10.0.0.2:8790",
		BilibiliCookie: "SESSDATA=sample_only; bili_jct=sample_jct",
	}, 10*time.Second)
	if err != nil {
		t.Fatalf("StartPairing failed: %v", err)
	}
	defer sess.Close()

	base := fmt.Sprintf("http://127.0.0.1:%d", sess.Port)

	// 1) Wrong token must be rejected with 403.
	reqBad, _ := http.NewRequest(http.MethodGet, base+"/pair", nil)
	reqBad.Header.Set("X-Pair-Token", "wrong")
	respBad, err := http.DefaultClient.Do(reqBad)
	if err != nil {
		t.Fatal(err)
	}
	_ = respBad.Body.Close()
	if respBad.StatusCode != http.StatusForbidden {
		t.Fatalf("expected 403 for wrong token, got %d", respBad.StatusCode)
	}

	// 2) Valid token fetches payload once.
	reqOK, _ := http.NewRequest(http.MethodGet, base+"/pair", nil)
	reqOK.Header.Set("X-Pair-Token", sess.Code)
	respOK, err := http.DefaultClient.Do(reqOK)
	if err != nil {
		t.Fatal(err)
	}
	var got ConfigPayload
	if err := json.NewDecoder(respOK.Body).Decode(&got); err != nil {
		t.Fatal(err)
	}
	_ = respOK.Body.Close()
	if got.AvmToken != "ephemeral-tok" || got.SpatialOrigin != "http://10.0.0.2:8790" || !got.TrustedUSB {
		t.Fatalf("unexpected payload: %+v", got)
	}
	if _, err := StartPairing("127.0.0.1", "192.168.1.20", ConfigPayload{
		DesktopID: "550e8400-e29b-41d4-a716-446655440000", DesktopName: "Test PC",
		AvmOrigin: "http://192.168.1.20:8770",
	}, 10*time.Second); err == nil {
		t.Fatal("non-loopback advertised pairing must be rejected")
	}
	if _, err := StartPairing("0.0.0.0", "127.0.0.1", ConfigPayload{
		DesktopID: "550e8400-e29b-41d4-a716-446655440000", DesktopName: "Test PC",
		AvmOrigin: "http://192.168.1.20:8770",
	}, 10*time.Second); err == nil {
		t.Fatal("non-loopback bind host must be rejected")
	}

	// 3) Replay with same token MUST return 410 Gone (burned on first read).
	reqReplay, _ := http.NewRequest(http.MethodGet, base+"/pair", nil)
	reqReplay.Header.Set("X-Pair-Token", sess.Code)
	respReplay, err := http.DefaultClient.Do(reqReplay)
	if err != nil {
		t.Fatal(err)
	}
	_ = respReplay.Body.Close()
	if respReplay.StatusCode != http.StatusGone {
		t.Fatalf("expected 410 Gone on replay, got %d", respReplay.StatusCode)
	}

	// 4) POST /ack completes Wait cleanly.
	waitDone := make(chan AckResult, 1)
	go func() {
		ack, werr := sess.Wait(context.Background())
		if werr == nil {
			waitDone <- ack
		}
	}()

	ackBody := []byte(`{"ok":true,"avm":true,"spatial":true,"bilibili":true,"message":"已同步"}`)
	reqAck, _ := http.NewRequest(http.MethodPost, base+"/ack", bytes.NewReader(ackBody))
	reqAck.Header.Set("X-Pair-Token", sess.Code)
	respAck, err := http.DefaultClient.Do(reqAck)
	if err != nil {
		t.Fatal(err)
	}
	_ = respAck.Body.Close()
	if respAck.StatusCode != http.StatusOK {
		t.Fatalf("expected 200 on /ack, got %d", respAck.StatusCode)
	}

	select {
	case ack := <-waitDone:
		if !ack.OK || !ack.Bilibili || ack.Message != "已同步" {
			t.Fatalf("unexpected ack: %+v", ack)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("Wait did not unblock after /ack")
	}
}

func TestConfigPayloadAvmEnabledSerialization(t *testing.T) {
	boolPtr := func(v bool) *bool { return &v }
	cases := []struct {
		name      string
		val       *bool
		wantKey   bool
		wantValue bool
	}{
		{"nil omitted", nil, false, false},
		{"explicit false preserved", boolPtr(false), true, false},
		{"explicit true preserved", boolPtr(true), true, true},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			sess, err := StartPairing("127.0.0.1", "127.0.0.1", ConfigPayload{
				DesktopID:   "550e8400-e29b-41d4-a716-446655440000",
				DesktopName: "Test PC",
				AvmOrigin:   "http://10.0.0.2:8770",
				AvmToken:    "shared-token",
				AvmEnabled:  tc.val,
			}, 10*time.Second)
			if err != nil {
				t.Fatal(err)
			}
			defer sess.Close()
			req, _ := http.NewRequest(http.MethodGet, fmt.Sprintf("http://127.0.0.1:%d/pair", sess.Port), nil)
			req.Header.Set("X-Pair-Token", sess.Code)
			resp, err := http.DefaultClient.Do(req)
			if err != nil {
				t.Fatal(err)
			}
			defer resp.Body.Close()
			var raw map[string]any
			if err := json.NewDecoder(resp.Body).Decode(&raw); err != nil {
				t.Fatal(err)
			}
			v, exists := raw["avm_enabled"]
			if exists != tc.wantKey {
				t.Fatalf("avm_enabled presence=%v want %v raw=%v", exists, tc.wantKey, raw)
			}
			if tc.wantKey && v != tc.wantValue {
				t.Fatalf("avm_enabled=%v want %v", v, tc.wantValue)
			}
		})
	}
}

type roundTripFunc func(*http.Request) (*http.Response, error)

func (f roundTripFunc) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func TestVerifyCookieHeaderBackfillsAndCorrectsDedeUserID(t *testing.T) {
	cli := &BiliClient{
		HTTP: &http.Client{
			Transport: roundTripFunc(func(r *http.Request) (*http.Response, error) {
				if !strings.Contains(r.Header.Get("Cookie"), "SESSDATA=abc%2Cdef") {
					t.Fatalf("missing escaped SESSDATA in cookie header: %q", r.Header.Get("Cookie"))
				}
				body := `{"code":0,"data":{"isLogin":true,"mid":9527001,"uname":"大会员测试"}}`
				return &http.Response{
					StatusCode: http.StatusOK,
					Header:     http.Header{"Content-Type": []string{"application/json"}},
					Body:       io.NopCloser(strings.NewReader(body)),
				}, nil
			}),
		},
	}
	sess, err := cli.VerifyCookieHeader(context.Background(), "SESSDATA=abc,def")
	if err != nil {
		t.Fatalf("VerifyCookieHeader failed: %v", err)
	}
	if sess.Cookies["DedeUserID"] != "9527001" || !strings.Contains(sess.CookieHeader, "DedeUserID=9527001") {
		t.Fatalf("expected DedeUserID backfilled from nav mid, got jar=%+v hdr=%q", sess.Cookies, sess.CookieHeader)
	}
	// Mismatched DedeUserID + stale ckMd5 must be corrected to verified nav mid
	sess2, err := cli.VerifyCookieHeader(context.Background(), "SESSDATA=abc,def; DedeUserID=111111; DedeUserID__ckMd5=stalehash")
	if err != nil {
		t.Fatalf("VerifyCookieHeader mismatch test failed: %v", err)
	}
	if sess2.Cookies["DedeUserID"] != "9527001" || sess2.Cookies["DedeUserID__ckMd5"] != "" || !strings.Contains(sess2.CookieHeader, "DedeUserID=9527001") {
		t.Fatalf("expected mismatched DedeUserID corrected and stale ckMd5 dropped, got jar=%+v hdr=%q", sess2.Cookies, sess2.CookieHeader)
	}
}

func assertValidAppSignedForm(t *testing.T, rawForm string) {
	t.Helper()
	idx := strings.LastIndex(rawForm, "&sign=")
	if idx <= 0 {
		t.Fatalf("missing trailing &sign= in signed form: %q", rawForm)
	}
	unsigned := rawForm[:idx]
	gotSign := rawForm[idx+len("&sign="):]
	if strings.Contains(unsigned, "+") {
		t.Fatalf("RFC 3986 app form must not use '+' for spaces: %q", unsigned)
	}
	parts := strings.Split(unsigned, "&")
	prevKey := ""
	hasAppKey, hasTs := false, false
	for _, p := range parts {
		k, v, ok := strings.Cut(p, "=")
		if !ok || k == "" {
			t.Fatalf("malformed form pair %q in %q", p, rawForm)
		}
		if prevKey != "" && k < prevKey {
			t.Fatalf("form keys not sorted: %q after %q in %q", k, prevKey, rawForm)
		}
		prevKey = k
		if k == "appkey" && v == biliAppKey {
			hasAppKey = true
		}
		if k == "ts" && v != "" {
			hasTs = true
		}
	}
	if !hasAppKey || !hasTs {
		t.Fatalf("missing appkey or ts in signed form: %q", rawForm)
	}
	sum := md5.Sum([]byte(unsigned + biliAppSec))
	wantSign := hex.EncodeToString(sum[:])
	if gotSign != wantSign {
		t.Fatalf("invalid app sign: got=%s want=%s unsigned=%q", gotSign, wantSign, unsigned)
	}
}

func TestTVQRGenerateAndPollExtractsAccessKeyAndCookies(t *testing.T) {
	pollStep := 0
	cli := &BiliClient{
		HTTP: &http.Client{
			Transport: roundTripFunc(func(r *http.Request) (*http.Response, error) {
				switch r.URL.Path {
				case "/x/passport-tv-login/qrcode/auth_code":
					if r.Method != http.MethodPost {
						t.Fatalf("expected POST for TV auth_code, got %s", r.Method)
					}
					bodyBytes, _ := io.ReadAll(r.Body)
					q := string(bodyBytes)
					assertValidAppSignedForm(t, q)
					if !strings.Contains(q, "mobi_app=android_hd") {
						t.Fatalf("unexpected signed TV auth_code body: %q", q)
					}
					return &http.Response{
						StatusCode: http.StatusOK,
						Header:     http.Header{"Content-Type": []string{"application/json"}},
						Body:       io.NopCloser(strings.NewReader(`{"code":0,"data":{"url":"https://passport.bilibili.com/x/passport-tv-login/h5/qrcode/auth?auth_code=auth123","auth_code":"auth123"}}`)),
					}, nil
				case "/x/passport-tv-login/qrcode/poll":
					bodyBytes, _ := io.ReadAll(r.Body)
					q := string(bodyBytes)
					assertValidAppSignedForm(t, q)
					if !strings.Contains(q, "auth_code=auth123") {
						t.Fatalf("unexpected signed TV poll body: %q", q)
					}
					pollStep++
					var respBody string
					switch pollStep {
					case 1:
						respBody = `{"code":86039,"message":"二维码尚未确认"}`
					case 2:
						respBody = `{"code":86090,"message":"已扫码"}`
					case 3:
						respBody = `{"code":86038,"message":"已过期"}`
					default:
						respBody = `{"code":0,"data":{"access_token":"app_tok_xyz","refresh_token":"ref_tok_123","expires_in":15552000,"cookie_info":{"cookies":[{"name":"SESSDATA","value":"abc,def"},{"name":"bili_jct","value":"jct999"},{"name":"DedeUserID","value":"9527001"}]}}}`
					}
					return &http.Response{
						StatusCode: http.StatusOK,
						Header:     http.Header{"Content-Type": []string{"application/json"}},
						Body:       io.NopCloser(strings.NewReader(respBody)),
					}, nil
				case "/x/web-interface/nav":
					if !strings.Contains(r.Header.Get("Cookie"), "SESSDATA=abc%2Cdef") {
						t.Fatalf("expected escaped SESSDATA in nav verify, got %q", r.Header.Get("Cookie"))
					}
					return &http.Response{
						StatusCode: http.StatusOK,
						Header:     http.Header{"Content-Type": []string{"application/json"}},
						Body:       io.NopCloser(strings.NewReader(`{"code":0,"data":{"isLogin":true,"mid":9527001,"uname":"App推荐测试"}}`)),
					}, nil
				default:
					return nil, fmt.Errorf("unexpected path %s", r.URL.Path)
				}
			}),
		},
	}

	gen, err := cli.GenerateQR(context.Background())
	if err != nil {
		t.Fatalf("GenerateQR failed: %v", err)
	}
	if gen.QRCodeKey != "tv:auth123" || !strings.Contains(gen.URL, "auth_code=auth123") {
		t.Fatalf("unexpected GenerateQR result: %+v", gen)
	}

	p1, err := cli.PollQR(context.Background(), gen.QRCodeKey)
	if err != nil || p1.State != "waiting" {
		t.Fatalf("expected waiting, got %+v err=%v", p1, err)
	}
	p2, err := cli.PollQR(context.Background(), gen.QRCodeKey)
	if err != nil || p2.State != "scanned" {
		t.Fatalf("expected scanned, got %+v err=%v", p2, err)
	}
	p3, err := cli.PollQR(context.Background(), gen.QRCodeKey)
	if err != nil || p3.State != "expired" {
		t.Fatalf("expected expired, got %+v err=%v", p3, err)
	}
	p4, err := cli.PollQR(context.Background(), gen.QRCodeKey)
	if err != nil || p4.State != "confirmed" || p4.Session == nil {
		t.Fatalf("expected confirmed session, got %+v err=%v", p4, err)
	}
	if p4.Session.AccessKey != "app_tok_xyz" || p4.Session.RefreshToken != "ref_tok_123" || p4.Session.Mid != 9527001 || !strings.Contains(p4.Session.CookieHeader, "SESSDATA=abc%2Cdef") {
		t.Fatalf("unexpected TV QR session: %+v", p4.Session)
	}
}

func TestGenerateQRFallsBackToWebWhenTVUnavailable(t *testing.T) {
	cli := &BiliClient{
		HTTP: &http.Client{
			Transport: roundTripFunc(func(r *http.Request) (*http.Response, error) {
				switch r.URL.Path {
				case "/x/passport-tv-login/qrcode/auth_code":
					return &http.Response{
						StatusCode: http.StatusServiceUnavailable,
						Body:       io.NopCloser(strings.NewReader(`{"code":-503}`)),
					}, nil
				case "/x/passport-login/web/qrcode/generate":
					return &http.Response{
						StatusCode: http.StatusOK,
						Header:     http.Header{"Content-Type": []string{"application/json"}},
						Body:       io.NopCloser(strings.NewReader(`{"code":0,"data":{"url":"https://passport.bilibili.com/web/qr","qrcode_key":"webkey99"}}`)),
					}, nil
				default:
					return nil, fmt.Errorf("unexpected path %s", r.URL.Path)
				}
			}),
		},
	}
	gen, err := cli.GenerateQR(context.Background())
	if err != nil {
		t.Fatalf("GenerateQR fallback failed: %v", err)
	}
	if gen.QRCodeKey != "webkey99" || gen.URL != "https://passport.bilibili.com/web/qr" {
		t.Fatalf("unexpected fallback result: %+v", gen)
	}
}

func TestPairingPayloadBilibiliAccessKeyContract(t *testing.T) {
	// Reject orphan access_key without cookie
	if _, err := StartPairing("127.0.0.1", "127.0.0.1", ConfigPayload{
		DesktopID:         "550e8400-e29b-41d4-a716-446655440000",
		DesktopName:       "Test PC",
		BilibiliAccessKey: "orphan_key",
	}, 10*time.Second); err == nil {
		t.Fatal("expected StartPairing to reject BilibiliAccessKey without BilibiliCookie")
	}

	// Paired cookie + access_key round-trips cleanly
	sess, err := StartPairing("127.0.0.1", "127.0.0.1", ConfigPayload{
		DesktopID:         "550e8400-e29b-41d4-a716-446655440000",
		DesktopName:       "Test PC",
		BilibiliCookie:    "SESSDATA=sample_only; bili_jct=sample_jct",
		BilibiliAccessKey: "app_access_tok",
	}, 10*time.Second)
	if err != nil {
		t.Fatalf("StartPairing failed: %v", err)
	}
	defer sess.Close()

	req, _ := http.NewRequest(http.MethodGet, fmt.Sprintf("http://127.0.0.1:%d/pair", sess.Port), nil)
	req.Header.Set("X-Pair-Token", sess.Code)
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	var got ConfigPayload
	if err := json.NewDecoder(resp.Body).Decode(&got); err != nil {
		t.Fatal(err)
	}
	if got.BilibiliCookie == "" || got.BilibiliAccessKey != "app_access_tok" {
		t.Fatalf("expected bilibili_access_key in payload, got %+v", got)
	}
}
