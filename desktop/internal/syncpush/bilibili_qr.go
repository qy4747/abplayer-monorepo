package syncpush

import (
	"bufio"
	"context"
	"crypto/md5"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"time"

	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/crypto"
)

const (
	biliUA        = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
	biliAppKey    = "dfca71928277209b"
	biliAppSec    = "b5475a8825547a4fc26c7d518eaaa02e"
	biliAppUA     = "Mozilla/5.0 BiliDroid/2.0.1 (bbcallen@gmail.com) os/android model/android_hd mobi_app/android_hd build/2001100 channel/master innerVer/2001100 osVer/15 network/2"
	tvQRKeyPrefix = "tv:"
)

// BiliSession represents a verified local Bilibili session persisted ONLY via DPAPI encryption.
type BiliSession struct {
	LoggedIn     bool              `json:"logged_in"`
	Mid          int64             `json:"mid"`
	Username     string            `json:"username"`
	CookieHeader string            `json:"cookie_header"`
	AccessKey    string            `json:"access_key,omitempty"`
	RefreshToken string            `json:"refresh_token,omitempty"`
	Cookies      map[string]string `json:"cookies,omitempty"`
	UpdatedAt    time.Time         `json:"updated_at"`
}

// QRGenerateResult holds the official Bilibili passport QR login payload.
type QRGenerateResult struct {
	URL       string
	QRCodeKey string
}

// QRPollResult describes the live status of a Bilibili QR scan.
type QRPollResult struct {
	State   string // "waiting" | "scanned" | "expired" | "confirmed" | "error"
	Message string
	Session *BiliSession
}

// BiliClient manages native QR login, Netscape cookie import, nav verification, and DPAPI storage.
type BiliClient struct {
	HTTP *http.Client
}

func NewBiliClient() *BiliClient {
	return &BiliClient{
		HTTP: &http.Client{Timeout: 10 * time.Second},
	}
}

func sessionStorePath() string {
	return filepath.Join(config.ConfigDir(), "bili_session.dpapi")
}

// LoadSession decrypts the DPAPI-protected local Bilibili session (returns zero value if absent).
func LoadSession() (BiliSession, error) {
	raw, err := os.ReadFile(sessionStorePath())
	if err != nil {
		if os.IsNotExist(err) {
			return BiliSession{}, nil
		}
		return BiliSession{}, err
	}
	plain, err := crypto.Unprotect(raw)
	if err != nil {
		return BiliSession{}, err
	}
	var s BiliSession
	if err := json.Unmarshal(plain, &s); err != nil {
		return BiliSession{}, err
	}
	return s, nil
}

// SaveSession encrypts and atomically saves the session via Windows DPAPI (zero plaintext on disk).
func SaveSession(s BiliSession) error {
	if err := os.MkdirAll(config.ConfigDir(), 0o700); err != nil {
		return err
	}
	s.UpdatedAt = time.Now()
	plain, err := json.Marshal(s)
	if err != nil {
		return err
	}
	enc, err := crypto.Protect(plain)
	if err != nil {
		return err
	}
	tmp := sessionStorePath() + ".tmp"
	if err := os.WriteFile(tmp, enc, 0o600); err != nil {
		return err
	}
	return os.Rename(tmp, sessionStorePath())
}

// ClearSession removes the DPAPI-encrypted session file.
func ClearSession() error {
	err := os.Remove(sessionStorePath())
	if os.IsNotExist(err) {
		return nil
	}
	return err
}

func rfc3986Encode(value string) string {
	const hexUpper = "0123456789ABCDEF"
	var sb strings.Builder
	sb.Grow(len(value) * 2)
	for i := 0; i < len(value); i++ {
		b := value[i]
		if (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || (b >= '0' && b <= '9') ||
			b == '_' || b == '.' || b == '-' || b == '~' {
			sb.WriteByte(b)
		} else {
			sb.WriteByte('%')
			sb.WriteByte(hexUpper[(b>>4)&0x0F])
			sb.WriteByte(hexUpper[b&0x0F])
		}
	}
	return sb.String()
}

func signAppParams(params map[string]string, nowSec int64) string {
	merged := make(map[string]string, len(params)+2)
	for k, v := range params {
		if k == "" || k == "sign" {
			continue
		}
		merged[k] = v
	}
	merged["appkey"] = biliAppKey
	merged["ts"] = strconv.FormatInt(nowSec, 10)
	keys := make([]string, 0, len(merged))
	for k := range merged {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	var sb strings.Builder
	for i, k := range keys {
		if i > 0 {
			sb.WriteByte('&')
		}
		sb.WriteString(rfc3986Encode(k))
		sb.WriteByte('=')
		sb.WriteString(rfc3986Encode(merged[k]))
	}
	query := sb.String()
	sum := md5.Sum([]byte(query + biliAppSec))
	return query + "&sign=" + hex.EncodeToString(sum[:])
}

// GenerateQR requests a fresh Bilibili QR code, preferring TV/HD QR login so one scan yields
// both App access_key (mobile recommendation feed) and full Web cookies, with automatic Web QR fallback.
func (c *BiliClient) GenerateQR(ctx context.Context) (QRGenerateResult, error) {
	if res, ok := c.generateTVQR(ctx); ok {
		return res, nil
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodGet,
		"https://passport.bilibili.com/x/passport-login/web/qrcode/generate", nil)
	if err != nil {
		return QRGenerateResult{}, err
	}
	req.Header.Set("User-Agent", biliUA)
	req.Header.Set("Referer", "https://www.bilibili.com/")
	resp, err := c.HTTP.Do(req)
	if err != nil {
		return QRGenerateResult{}, err
	}
	defer resp.Body.Close()
	var body struct {
		Code int `json:"code"`
		Data struct {
			URL       string `json:"url"`
			QRCodeKey string `json:"qrcode_key"`
		} `json:"data"`
	}
	if err := json.NewDecoder(io.LimitReader(resp.Body, 512<<10)).Decode(&body); err != nil {
		return QRGenerateResult{}, err
	}
	if body.Code != 0 || body.Data.URL == "" || body.Data.QRCodeKey == "" {
		return QRGenerateResult{}, fmt.Errorf("获取 B 站二维码失败 (code=%d)", body.Code)
	}
	return QRGenerateResult{URL: body.Data.URL, QRCodeKey: body.Data.QRCodeKey}, nil
}

func (c *BiliClient) generateTVQR(ctx context.Context) (QRGenerateResult, bool) {
	form := signAppParams(map[string]string{
		"local_id": "0",
		"platform": "android",
		"mobi_app": "android_hd",
	}, time.Now().Unix())
	req, err := http.NewRequestWithContext(ctx, http.MethodPost,
		"https://passport.bilibili.com/x/passport-tv-login/qrcode/auth_code", strings.NewReader(form))
	if err != nil {
		return QRGenerateResult{}, false
	}
	req.Header.Set("Content-Type", "application/x-www-form-urlencoded")
	req.Header.Set("User-Agent", biliAppUA)
	resp, err := c.HTTP.Do(req)
	if err != nil {
		return QRGenerateResult{}, false
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return QRGenerateResult{}, false
	}
	var body struct {
		Code int `json:"code"`
		Data struct {
			URL      string `json:"url"`
			AuthCode string `json:"auth_code"`
		} `json:"data"`
	}
	if err := json.NewDecoder(io.LimitReader(resp.Body, 512<<10)).Decode(&body); err != nil {
		return QRGenerateResult{}, false
	}
	authCode := strings.TrimSpace(body.Data.AuthCode)
	scanURL := strings.TrimSpace(body.Data.URL)
	if body.Code != 0 || authCode == "" || scanURL == "" {
		return QRGenerateResult{}, false
	}
	return QRGenerateResult{URL: scanURL, QRCodeKey: tvQRKeyPrefix + authCode}, true
}

// PollQR checks scan status and extracts verified auth cookies (plus App access_key on TV QR login) on confirmation.
func (c *BiliClient) PollQR(ctx context.Context, qrKey string) (QRPollResult, error) {
	if strings.HasPrefix(qrKey, tvQRKeyPrefix) {
		return c.pollTVQR(ctx, strings.TrimSpace(strings.TrimPrefix(qrKey, tvQRKeyPrefix)))
	}
	u := "https://passport.bilibili.com/x/passport-login/web/qrcode/poll?qrcode_key=" + url.QueryEscape(qrKey)
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, u, nil)
	if err != nil {
		return QRPollResult{State: "error"}, err
	}
	req.Header.Set("User-Agent", biliUA)
	req.Header.Set("Referer", "https://www.bilibili.com/")
	resp, err := c.HTTP.Do(req)
	if err != nil {
		return QRPollResult{State: "error"}, err
	}
	defer resp.Body.Close()

	var body struct {
		Code int `json:"code"`
		Data struct {
			URL     string `json:"url"`
			Code    int    `json:"code"`
			Message string `json:"message"`
		} `json:"data"`
	}
	if err := json.NewDecoder(io.LimitReader(resp.Body, 512<<10)).Decode(&body); err != nil {
		return QRPollResult{State: "error"}, err
	}
	switch body.Data.Code {
	case 86101:
		return QRPollResult{State: "waiting", Message: "等待手机 B 站扫码"}, nil
	case 86090:
		return QRPollResult{State: "scanned", Message: "已扫码，请在手机确认"}, nil
	case 86038:
		return QRPollResult{State: "expired", Message: "二维码已过期，请刷新"}, nil
	case 0:
		jar := map[string]string{}
		for _, ck := range resp.Cookies() {
			if ck.Name != "" && ck.Value != "" {
				jar[ck.Name] = ck.Value
			}
		}
		// Fallback: extract auth cookies from confirmation redirect URL query params
		if parsed, perr := url.Parse(body.Data.URL); perr == nil {
			q := parsed.Query()
			for _, name := range []string{"SESSDATA", "bili_jct", "DedeUserID", "DedeUserID__ckMd5", "sid"} {
				if jar[name] == "" && q.Get(name) != "" {
					jar[name] = q.Get(name)
				}
			}
		}
		header := BuildCookieHeader(jar)
		sess, err := c.VerifyCookieHeader(ctx, header)
		if err != nil {
			return QRPollResult{State: "error", Message: err.Error()}, err
		}
		return QRPollResult{State: "confirmed", Message: "登录成功", Session: &sess}, nil
	default:
		msg := body.Data.Message
		if msg == "" {
			msg = fmt.Sprintf("状态码 %d", body.Data.Code)
		}
		return QRPollResult{State: "error", Message: msg}, nil
	}
}

func (c *BiliClient) pollTVQR(ctx context.Context, authCode string) (QRPollResult, error) {
	if authCode == "" {
		return QRPollResult{State: "expired", Message: "二维码已过期，请刷新"}, nil
	}
	form := signAppParams(map[string]string{
		"auth_code": authCode,
		"local_id":  "0",
	}, time.Now().Unix())
	req, err := http.NewRequestWithContext(ctx, http.MethodPost,
		"https://passport.bilibili.com/x/passport-tv-login/qrcode/poll", strings.NewReader(form))
	if err != nil {
		return QRPollResult{State: "error"}, err
	}
	req.Header.Set("Content-Type", "application/x-www-form-urlencoded")
	req.Header.Set("User-Agent", biliAppUA)
	resp, err := c.HTTP.Do(req)
	if err != nil {
		return QRPollResult{State: "error", Message: "网络连接异常，请稍候"}, err
	}
	defer resp.Body.Close()

	var body struct {
		Code    int    `json:"code"`
		Message string `json:"message"`
		Data    struct {
			AccessToken  string `json:"access_token"`
			RefreshToken string `json:"refresh_token"`
			TokenInfo    struct {
				AccessToken  string `json:"access_token"`
				RefreshToken string `json:"refresh_token"`
			} `json:"token_info"`
			CookieInfo struct {
				Cookies []struct {
					Name  string `json:"name"`
					Value string `json:"value"`
				} `json:"cookies"`
			} `json:"cookie_info"`
		} `json:"data"`
	}
	if err := json.NewDecoder(io.LimitReader(resp.Body, 512<<10)).Decode(&body); err != nil {
		return QRPollResult{State: "error", Message: "状态查询失败"}, err
	}
	switch body.Code {
	case 86039:
		return QRPollResult{State: "waiting", Message: "等待手机 B 站扫码"}, nil
	case 86090:
		return QRPollResult{State: "scanned", Message: "已扫码，请在手机确认"}, nil
	case 86038:
		return QRPollResult{State: "expired", Message: "二维码已过期，请刷新"}, nil
	case 0:
		jar := map[string]string{}
		for _, ck := range body.Data.CookieInfo.Cookies {
			name := strings.TrimSpace(ck.Name)
			val := strings.TrimSpace(ck.Value)
			if name != "" && val != "" {
				jar[name] = normalizeCookieValue(name, val)
			}
		}
		for _, ck := range resp.Cookies() {
			if ck.Name != "" && ck.Value != "" && jar[ck.Name] == "" {
				jar[ck.Name] = normalizeCookieValue(ck.Name, ck.Value)
			}
		}
		header := BuildCookieHeader(jar)
		sess, err := c.VerifyCookieHeader(ctx, header)
		if err != nil {
			return QRPollResult{State: "error", Message: err.Error()}, err
		}
		accessKey := strings.TrimSpace(body.Data.AccessToken)
		if accessKey == "" {
			accessKey = strings.TrimSpace(body.Data.TokenInfo.AccessToken)
		}
		refreshTok := strings.TrimSpace(body.Data.RefreshToken)
		if refreshTok == "" {
			refreshTok = strings.TrimSpace(body.Data.TokenInfo.RefreshToken)
		}
		sess.AccessKey = accessKey
		sess.RefreshToken = refreshTok
		return QRPollResult{State: "confirmed", Message: "登录成功", Session: &sess}, nil
	default:
		msg := strings.TrimSpace(body.Message)
		if msg == "" {
			msg = fmt.Sprintf("状态码 %d", body.Code)
		}
		return QRPollResult{State: "error", Message: msg}, nil
	}
}

// VerifyCookieHeader validates a semicolon-delimited cookie header against /x/web-interface/nav.
func (c *BiliClient) VerifyCookieHeader(ctx context.Context, rawHeader string) (BiliSession, error) {
	jar := ParseCookieInput(rawHeader)
	if jar["SESSDATA"] == "" {
		return BiliSession{}, errors.New("未检测到有效的 B 站 SESSDATA 凭据")
	}
	header := BuildCookieHeader(jar)
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, "https://api.bilibili.com/x/web-interface/nav", nil)
	if err != nil {
		return BiliSession{}, err
	}
	req.Header.Set("User-Agent", biliUA)
	req.Header.Set("Referer", "https://www.bilibili.com/")
	req.Header.Set("Cookie", header)

	resp, err := c.HTTP.Do(req)
	if err != nil {
		return BiliSession{}, err
	}
	defer resp.Body.Close()

	var nav struct {
		Code int `json:"code"`
		Data struct {
			IsLogin bool   `json:"isLogin"`
			Mid     int64  `json:"mid"`
			Uname   string `json:"uname"`
		} `json:"data"`
	}
	if err := json.NewDecoder(io.LimitReader(resp.Body, 1<<20)).Decode(&nav); err != nil {
		return BiliSession{}, err
	}
	if nav.Code != 0 || !nav.Data.IsLogin || nav.Data.Mid <= 0 {
		return BiliSession{}, errors.New("B 站登录态已失效或校验未通过")
	}
	verifiedMid := fmt.Sprintf("%d", nav.Data.Mid)
	if jar["DedeUserID"] != verifiedMid {
		if jar["DedeUserID"] != "" {
			delete(jar, "DedeUserID__ckMd5")
		}
		jar["DedeUserID"] = verifiedMid
		header = BuildCookieHeader(jar)
	}
	return BiliSession{
		LoggedIn:     true,
		Mid:          nav.Data.Mid,
		Username:     nav.Data.Uname,
		CookieHeader: header,
		Cookies:      jar,
		UpdatedAt:    time.Now(),
	}, nil
}

func isBilibiliDomain(raw string) bool {
	dom := strings.TrimPrefix(strings.ToLower(strings.TrimSpace(raw)), ".")
	return dom == "bilibili.com" || strings.HasSuffix(dom, ".bilibili.com")
}

func normalizeCookieValue(name, val string) string {
	if strings.EqualFold(name, "SESSDATA") && strings.Contains(val, ",") {
		return strings.ReplaceAll(val, ",", "%2C")
	}
	return val
}

// ParseCookieInput parses either Netscape cookies.txt format or a raw semicolon Cookie header.
func ParseCookieInput(raw string) map[string]string {
	out := map[string]string{}
	trimmed := strings.TrimSpace(raw)
	if trimmed == "" {
		return out
	}
	// Detect Netscape cookies.txt (tab-separated 7 columns, including #HttpOnly_ entries)
	if strings.Contains(trimmed, "\t") {
		sc := bufio.NewScanner(strings.NewReader(trimmed))
		for sc.Scan() {
			line := strings.TrimSpace(sc.Text())
			if line == "" {
				continue
			}
			if strings.HasPrefix(line, "#HttpOnly_") {
				line = strings.TrimPrefix(line, "#HttpOnly_")
			} else if strings.HasPrefix(line, "#") {
				continue
			}
			cols := strings.Split(line, "\t")
			if len(cols) < 7 {
				continue
			}
			if !isBilibiliDomain(cols[0]) {
				continue
			}
			name := strings.TrimSpace(cols[5])
			val := normalizeCookieValue(name, strings.TrimSpace(cols[6]))
			if name != "" && val != "" {
				out[name] = val
			}
		}
		if len(out) > 0 {
			return out
		}
	}
	// Semicolon-delimited Cookie header
	for _, part := range strings.Split(trimmed, ";") {
		part = strings.TrimSpace(part)
		k, v, ok := strings.Cut(part, "=")
		if !ok {
			continue
		}
		k = strings.TrimSpace(k)
		v = normalizeCookieValue(k, strings.TrimSpace(v))
		if k != "" && v != "" {
			out[k] = v
		}
	}
	return out
}

// BuildCookieHeader joins cookie pairs cleanly with SESSDATA comma escaping matching BilibiliClient.Auth.cs.
func BuildCookieHeader(jar map[string]string) string {
	priority := []string{"SESSDATA", "bili_jct", "DedeUserID", "DedeUserID__ckMd5", "buvid3", "buvid4", "sid"}
	seen := map[string]bool{}
	var parts []string
	appendPair := func(k, v string) {
		if k == "" || v == "" || seen[k] {
			return
		}
		seen[k] = true
		v = normalizeCookieValue(k, v)
		parts = append(parts, k+"="+v)
	}
	for _, k := range priority {
		if v, ok := jar[k]; ok {
			appendPair(k, v)
		}
	}
	for k, v := range jar {
		appendPair(k, v)
	}
	return strings.Join(parts, "; ")
}

// ToNetscapeTxt exports Bilibili cookies into Netscape format for optional spatial-3d-server sync.
func ToNetscapeTxt(jar map[string]string) string {
	var b strings.Builder
	b.WriteString("# Netscape HTTP Cookie File\n")
	exp := time.Now().Add(180 * 24 * time.Hour).Unix()
	for k, v := range jar {
		if k == "" || v == "" {
			continue
		}
		fmt.Fprintf(&b, ".bilibili.com\tTRUE\t/\tTRUE\t%d\t%s\t%s\n", exp, k, normalizeCookieValue(k, v))
	}
	return b.String()
}
