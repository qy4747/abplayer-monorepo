package adb

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"time"
	"unicode"
	"unicode/utf8"

	"ab-player-desktop/internal/config"
)

const (
	sceneProtocol           = 1
	maxSceneBytes           = 512 << 20
	maxCreatorManifestBytes = 8192
	maxCreatorScenes        = 128
	maxSceneScanDepth       = 6
	maxSceneScanFiles       = 512
	creatorFolder           = "Creators"
	unityFSHeaderSHA256     = "994e57aa327325e4db4b7c3c3e61f22fc01d84ff6f882e5c63ec78d001ac0eb5"
)

var unityFSMagic = []byte("UnityFS\x00")

type Scene struct {
	ID        string `json:"id"`
	Title     string `json:"title"`
	External  bool   `json:"external"`
	Creator   bool   `json:"-"`
	Bytes     int64  `json:"bytes"`
	SHA256    string `json:"sha256"`
	Installed bool   `json:"-"`
	Damaged   bool   `json:"-"`
	// Legacy direct copies on older headsets retain only a localized basename.
	deviceFile string
	rootCopy   bool
	// Flexible headsets track the exact normalized relative path under ABPlayerScenes/.
	devicePath string
	legacyPair bool
}

type sceneCatalog struct {
	CreatorPackageVersion int     `json:"creator_package_version,omitempty"`
	RootScenePackages     bool    `json:"root_scene_packages,omitempty"`
	FlexibleScenePaths    bool    `json:"flexible_scene_paths,omitempty"`
	Protocol              int     `json:"protocol_version"`
	Version               int     `json:"scene_protocol_version"`
	Package               string  `json:"android_package"`
	AppVersion            string  `json:"apk_version"`
	Unity                 string  `json:"unity_version"`
	Platform              string  `json:"platform"`
	Scenes                []Scene `json:"scenes"`
}

type creatorManifest struct {
	Schema   int    `json:"schema"`
	Platform string `json:"platform"`
	Unity    string `json:"unity"`
	ID       string `json:"id"`
	Title    string `json:"title"`
	Subtitle string `json:"subtitle"`
	SHA256   string `json:"sha256"`
	Bytes    int64  `json:"bytes"`
}

var (
	sceneID        = regexp.MustCompile(`^[a-z0-9][a-z0-9-]{0,62}$`)
	creatorID      = regexp.MustCompile(`^user-[a-z0-9][a-z0-9-]{0,57}$`)
	sceneDigest    = regexp.MustCompile(`^[a-f0-9]{64}$`)
	copySuffixRe   = regexp.MustCompile(`(?:\s*(?:\(\d+\)|（\d+）|\[\d+\]))+$`)
)

func stripSceneCopySuffix(stem string) string {
	trimmed := strings.TrimSpace(stem)
	if trimmed == "" {
		return ""
	}
	return strings.TrimSpace(copySuffixRe.ReplaceAllString(trimmed, ""))
}

func isSupportedScenePlatform(platform string) bool {
	return platform == "quest-android" || platform == "android-xr"
}

func isValidDynamicSceneID(id string) bool {
	return id != "passthrough" && sceneID.MatchString(id)
}

func parseSceneCatalog(data string, version string) ([]Scene, error) {
	index, err := parseSceneCatalogFull(data, version)
	if err != nil {
		return nil, err
	}
	return index.Scenes, nil
}

func parseSceneCatalogFull(data string, version string) (sceneCatalog, error) {
	var index sceneCatalog
	if len(data) > 65536 || json.Unmarshal([]byte(data), &index) != nil || index.Protocol != config.ProtocolVersion ||
		index.Version != sceneProtocol || index.Package != config.DefaultAppID || index.Unity == "" ||
		!isSupportedScenePlatform(index.Platform) || version == "" || index.AppVersion != version || len(index.Scenes) == 0 {
		return sceneCatalog{}, errors.New("场景清单与已装应用不匹配，请在头显上打开新版 ABPlayer 后刷新")
	}
	// The device's export is untrusted. Only validated IDs become file names.
	seen := map[string]bool{}
	for _, s := range index.Scenes {
		if !sceneID.MatchString(s.ID) || seen[s.ID] || s.ID == "passthrough" ||
			strings.TrimSpace(s.Title) == "" || strings.ContainsAny(s.Title, "\r\n") ||
			(s.External && (s.Bytes < 0 || (s.SHA256 != "" && !sceneDigest.MatchString(s.SHA256)))) ||
			(!s.External && (s.Bytes != 0 || s.SHA256 != "")) {
			return sceneCatalog{}, errors.New("场景清单包含无效条目")
		}
		seen[s.ID] = true
	}
	return index, nil
}

func validCreatorText(s string) bool {
	for _, r := range s {
		if r == '<' || r == '>' || unicode.Is(unicode.Cc, r) || unicode.Is(unicode.Cf, r) {
			return false
		}
	}
	return true
}

// stripJSONTrailingCommas removes trailing commas before '}' or ']' outside JSON string literals.
func stripJSONTrailingCommas(data []byte) []byte {
	out := make([]byte, 0, len(data))
	inString := false
	escaped := false
	for i := 0; i < len(data); i++ {
		c := data[i]
		if inString {
			out = append(out, c)
			if escaped {
				escaped = false
			} else if c == '\\' {
				escaped = true
			} else if c == '"' {
				inString = false
			}
			continue
		}
		if c == '"' {
			inString = true
			out = append(out, c)
			continue
		}
		if c == ',' {
			j := i + 1
			for j < len(data) && (data[j] == ' ' || data[j] == '\t' || data[j] == '\r' || data[j] == '\n') {
				j++
			}
			if j < len(data) && (data[j] == '}' || data[j] == ']') {
				continue
			}
		}
		out = append(out, c)
	}
	return out
}

func parseCreatorManifest(data []byte, fileID, unityVersion string) (creatorManifest, error) {
	if len(data) == 0 || len(data) > maxCreatorManifestBytes || !utf8.Valid(data) {
		return creatorManifest{}, fmt.Errorf("创作者场景清单 %s 大小无效", fileID)
	}
	var m creatorManifest
	if err := json.Unmarshal(stripJSONTrailingCommas(data), &m); err != nil {
		return creatorManifest{}, fmt.Errorf("创作者场景清单 %s 格式无效", fileID)
	}
	if m.Schema != sceneProtocol || !isSupportedScenePlatform(m.Platform) ||
		(fileID != "" && m.ID != fileID) || !isValidDynamicSceneID(m.ID) ||
		!sceneDigest.MatchString(m.SHA256) || m.Bytes < 1 || m.Bytes > maxSceneBytes ||
		strings.TrimSpace(m.Title) == "" || utf8.RuneCountInString(m.Title) > 32 ||
		utf8.RuneCountInString(m.Subtitle) > 54 || !validCreatorText(m.Title+m.Subtitle) {
		return creatorManifest{}, fmt.Errorf("创作者场景清单 %s 字段无效或不兼容", fileID)
	}
	if unityVersion != "" && m.Unity != unityVersion {
		return creatorManifest{}, fmt.Errorf("创作者场景「%s」的 Unity 版本（%s）与当前头显端（%s）不匹配", m.Title, m.Unity, unityVersion)
	}
	return m, nil
}

type SceneAction int

const (
	ListScenes SceneAction = iota
	ImportScene
	RemoveScene
	RestoreScene
)

type SceneChange struct {
	Action        SceneAction
	Expected      Scene
	File          string
	Files         []string
	OnProgress    func(done, total int, title string, replacing bool)
	OnSkipBuiltin func(title string)
}

type sceneStore struct {
	shell   func(string) (string, error)
	push    func(string, string) error
	version string
}

// ManageScenes always binds a fresh USB probe to the serial captured before
// the chooser/confirmation. Never use a wireless receipt or another headset.
func (c *Client) ManageScenes(ctx context.Context, target Device, change SceneChange) ([]Scene, error) {
	if !target.OnlineHeadset() || !target.Installed || target.AppVer == "" {
		return nil, errors.New("请用 USB 连接已安装新版 ABPlayer 的头显")
	}
	devices, err := c.Devices(ctx, config.DefaultAppID)
	if err != nil {
		return nil, err
	}
	d := SelectHeadset(devices, target.Serial)
	if d == nil || !d.Installed || d.AppVer != target.AppVer || d.AppCode != target.AppCode {
		return nil, errors.New("头显或应用版本已变化，请刷新场景")
	}
	root := "/sdcard/Android/data/" + config.DefaultAppID + "/files/ABPlayerScenes"
	store := sceneStore{
		version: d.AppVer,
		shell: func(script string) (string, error) {
			return c.run(ctx, 30*time.Second, c.targetArgs(d.Serial, "shell", "cd "+shellQuote(root)+" || exit 1\n"+script)...)
		},
		push: func(file, name string) error {
			_, err := c.run(ctx, 5*time.Minute, c.targetArgs(d.Serial, "push", file, root+"/"+name)...)
			return err
		},
	}
	return store.manage(change)
}

func (st sceneStore) listFull() (sceneCatalog, []Scene, error) {
	data, err := st.shell("head -c 65537 catalog.json")
	if err != nil {
		return sceneCatalog{}, nil, fmt.Errorf("无法读取场景，请在头显上启动新版 ABPlayer 后刷新（%w）", err)
	}
	index, err := parseSceneCatalogFull(data, st.version)
	if err != nil {
		return sceneCatalog{}, nil, err
	}
	if index.FlexibleScenePaths {
		return st.listFlexible(index)
	}
	scenes := append([]Scene(nil), index.Scenes...)
	var script strings.Builder
	for _, s := range scenes {
		if s.External {
			const probe = "[ -f %[1]s ]; then h=$(head -c 8 %[1]s | sha256sum) && sum=$(sha256sum %[1]s) && sz=$(wc -c < %[1]s) && printf '%[2]s %%s %%s %%s\\n' \"${h%%%% *}\" \"${sum%%%% *}\" \"$sz\" || exit 1; "
			canonical := s.shellPath()
			script.WriteString("if ")
			if index.RootScenePackages && localizedSceneFile(s.Title+".abscene") {
				s.deviceFile = s.Title + ".abscene"
				fmt.Fprintf(&script, "[ ! -s %s ] && ", canonical)
				fmt.Fprintf(&script, probe, s.shellPath(), "localized")
				script.WriteString("elif ")
			}
			fmt.Fprintf(&script, probe, canonical, "bundle")
			fmt.Fprintf(&script, "elif [ -f %s.part ]; then echo partial; else echo missing; fi\n", s.ID)
		} else {
			fmt.Fprintf(&script, "if [ -f %s.hidden ]; then echo hidden; else echo builtin; fi\n", s.ID)
		}
	}
	out, err := st.shell(script.String())
	if err != nil {
		return sceneCatalog{}, nil, err
	}
	rows := strings.Split(strings.TrimSpace(out), "\n")
	if len(rows) != len(scenes) {
		return sceneCatalog{}, nil, errors.New("头显未返回完整的场景状态")
	}
	seenIDs := make(map[string]bool, len(scenes))
	for i, row := range rows {
		s := &scenes[i]
		seenIDs[s.ID] = true
		fields := strings.Fields(row)
		switch {
		case !s.External && len(fields) == 1 && (fields[0] == "builtin" || fields[0] == "hidden"):
			s.Installed = fields[0] == "builtin"
		case s.External && len(fields) == 1 && fields[0] == "missing":
		case s.External && len(fields) == 1 && fields[0] == "partial":
			s.Damaged = true
		case s.External && len(fields) == 4 && (fields[0] == "bundle" || fields[0] == "localized") && sceneDigest.MatchString(fields[1]) && sceneDigest.MatchString(fields[2]):
			if fields[0] == "localized" {
				if !index.RootScenePackages || !localizedSceneFile(s.Title+".abscene") {
					return sceneCatalog{}, nil, errors.New("无法识别头显场景文件名")
				}
				s.deviceFile = s.Title + ".abscene"
			}
			size, convErr := strconv.ParseInt(fields[3], 10, 64)
			if convErr != nil || size < 0 {
				return sceneCatalog{}, nil, errors.New("无法识别头显场景状态")
			}
			s.Bytes = size
			s.SHA256 = fields[2]
			s.Installed = fields[1] == unityFSHeaderSHA256 && size >= int64(len(unityFSMagic)) && size <= maxSceneBytes
			s.Damaged = !s.Installed
		default:
			return sceneCatalog{}, nil, errors.New("无法识别头显场景状态")
		}
	}
	creators, err := st.listCreators(index, seenIDs)
	if err != nil {
		return sceneCatalog{}, nil, err
	}
	scenes = append(scenes, creators...)
	return index, scenes, nil
}

func listCreatorsScript(includeRoot bool) string {
	globs := "Creators/*.abscene"
	if includeRoot {
		globs += " ./*.abscene"
	}
	return fmt.Sprintf(`for f in %s; do
  [ -f "$f" ] || continue
  b=${f##*/}; id=${b%%.abscene}
  kind=creator
  case "$f" in ./*)
    case "$id" in *[!a-z0-9-]*) kind=root;; *) continue;; esac
  ;; esac
  h=$(head -c 8 "$f" | sha256sum) && sz=$(wc -c < "$f") || exit 1
  if [ "${h%%%% *}" = "%x" ]; then
    case "$id" in *[!a-z0-9-]*) id="@$(printf '%%s' "$b" | base64 | tr -d '\r\n')";; esac
    header=$(head -c %d "$f" | base64 | tr -d '\r\n')
    printf '%%s %%s packed %%s %%s\n' "$kind" "$id" "$sz" "$header"
  else
    [ "$kind" = creator ] || continue
    case "$id" in ''|*[!a-z0-9-]*) continue;; esac
    sum=$(sha256sum "$f") || exit 1
    printf 'creator %%s %%s %%s %%s\n' "$id" "${h%%%% *}" "${sum%%%% *}" "$sz"
  fi
done
for f in Creators/*.json; do
  [ -f "$f" ] || continue
  b=${f#Creators/}; id=${b%%.json}
  case "$id" in ''|*[!a-z0-9-]*) continue;; esac
  [ -f "Creators/$id.abscene" ] || printf 'creator %%s missing\n' "$id"
done`, globs, sha256.Sum256([]byte(creatorMagic)), maxCreatorProbe)
}

func (st sceneStore) listCreators(index sceneCatalog, officialIDs map[string]bool) ([]Scene, error) {
	out, err := st.shell(listCreatorsScript(index.RootScenePackages))
	if err != nil {
		return nil, err
	}
	trimmed := strings.TrimSpace(out)
	if trimmed == "" {
		return nil, nil
	}
	var result []Scene
	seen := map[string]int{}
	for _, rawLine := range strings.Split(trimmed, "\n") {
		if len(result) >= maxCreatorScenes {
			break
		}
		fields := strings.Fields(rawLine)
		if len(fields) < 3 {
			continue
		}
		rootCopy := fields[0] == "root" && index.RootScenePackages
		if !rootCopy && fields[0] != "creator" {
			continue
		}
		id := fields[1]
		if len(fields) == 5 && fields[2] == "packed" && strings.HasPrefix(id, "@") {
			file := decodeSceneFilename(id[1:])
			if rootCopy {
				for _, s := range index.Scenes {
					if s.External && file == s.Title+".abscene" {
						file = ""
						break
					}
				}
			}
			if file == "" {
				continue
			}
			item := st.packedStatus(Scene{deviceFile: file, rootCopy: rootCopy, External: true, Creator: true}, fields[3], fields[4], index.Unity)
			if item.ID == "" || officialIDs[item.ID] {
				continue
			}
			if i, duplicate := seen[item.ID]; duplicate {
				// An empty placeholder has no manifest to claim the ID on the headset.
				if item.Installed && result[i].Damaged && result[i].Bytes == 0 {
					result[i] = item
				}
				continue
			}
			seen[item.ID] = len(result)
			result = append(result, item)
			continue
		}
		if _, duplicate := seen[id]; rootCopy || !isValidDynamicSceneID(id) || officialIDs[id] || duplicate {
			continue
		}
		seen[id] = len(result)
		item := Scene{ID: id, Title: id, External: true, Creator: true}
		if len(fields) == 5 && fields[2] == "packed" {
			result = append(result, st.packedStatus(item, fields[3], fields[4], index.Unity))
			continue
		}
		manifestRaw, mErr := st.shell("head -c 8193 " + creatorFolder + "/" + id + ".json")
		var spec creatorManifest
		var specOK bool
		if mErr == nil {
			if parsed, pErr := parseCreatorManifest([]byte(manifestRaw), id, index.Unity); pErr == nil {
				spec = parsed
				specOK = true
				item.Title = spec.Title
				item.Bytes = spec.Bytes
			}
		}
		switch {
		case len(fields) == 3 && fields[2] == "missing":
			item.Damaged = true
		case len(fields) == 5 && sceneDigest.MatchString(fields[2]) && sceneDigest.MatchString(fields[3]):
			size, convErr := strconv.ParseInt(fields[4], 10, 64)
			if convErr != nil || size < 0 {
				item.Damaged = true
			} else {
				item.Bytes = size
				item.SHA256 = fields[3]
				item.Installed = specOK && fields[2] == unityFSHeaderSHA256 && size == spec.Bytes && fields[3] == spec.SHA256
				item.Damaged = !item.Installed
			}
		default:
			item.Damaged = true
		}
		result = append(result, item)
	}
	return result, nil
}

func (st sceneStore) list() ([]Scene, error) {
	_, scenes, err := st.listFull()
	return scenes, err
}

type deviceSceneFile struct {
	relPath    string
	stem       string
	depth      int
	inCreators bool
	packed     bool
	size       int64
	hdrHash    string
	hdrB64     string
	hasJSON    bool
}

func listFlexibleScript(scenes []Scene) string {
	var b strings.Builder
	for _, s := range scenes {
		if !s.External {
			fmt.Fprintf(&b, "if [ -f %s.hidden ]; then printf 'builtin %s hidden\\n'; else printf 'builtin %s active\\n'; fi\n", s.ID, s.ID, s.ID)
		} else {
			fmt.Fprintf(&b, "if [ -f %s.part ]; then printf 'part %s\\n'; fi\n", s.ID, s.ID)
		}
	}
	fmt.Fprintf(&b, `find . -maxdepth %d ! -path . \( -name '.*' -o -name '__MACOSX' \) -prune -o -type f -print | while IFS= read -r f; do
  [ -f "$f" ] || continue
  [ -L "$f" ] && continue
  name=${f##*/}
  lower=$(printf '%%s' "$name" | tr 'A-Z' 'a-z')
  case "$lower" in
    *.abscene)
      sz=$(wc -c < "$f") || exit 1
      sz=$(printf '%%s' "$sz" | tr -d ' \t\r\n')
      [ "$sz" -gt 0 ] || continue
      rel=${f#./}
      rel_b64=$(printf '%%s' "$rel" | base64 | tr -d '\r\n')
      h=$(head -c 8 "$f" | sha256sum) || exit 1
      h=${h%%%% *}
      if [ "$h" = "%x" ]; then
        hdr=$(head -c %d "$f" | base64 | tr -d '\r\n')
        printf 'file %%s packed %%s %%s\n' "$rel_b64" "$sz" "$hdr"
      else
        stem=${f%%.*}
        hasjson=0
        [ -f "${stem}.json" ] && hasjson=1
        printf 'file %%s raw %%s %%s %%s\n' "$rel_b64" "$h" "$sz" "$hasjson"
      fi
      ;;
  esac
done
for f in Creators/*.json; do
  [ -f "$f" ] || continue
  b=${f#Creators/}; id=${b%%.json}
  case "$id" in ''|*[!a-z0-9-]*) continue;; esac
  [ -f "Creators/$id.abscene" ] || printf 'missing_legacy %%s\n' "$id"
done`, maxSceneScanDepth+1, sha256.Sum256([]byte(creatorMagic)), maxCreatorProbe)
	return b.String()
}

func orderDeviceFiles(files []deviceSceneFile, creatorPriority bool) []deviceSceneFile {
	out := append([]deviceSceneFile(nil), files...)
	bucket := func(f deviceSceneFile) int {
		if creatorPriority {
			if f.inCreators {
				if f.depth <= 1 {
					return 0
				}
				return 1
			}
			if f.depth == 0 {
				return 2
			}
			return 3
		}
		if !f.inCreators {
			if f.depth == 0 {
				return 0
			}
			return 1
		}
		if f.depth <= 1 {
			return 2
		}
		return 3
	}
	sort.Slice(out, func(i, j int) bool {
		bi, bj := bucket(out[i]), bucket(out[j])
		if bi != bj {
			return bi < bj
		}
		if out[i].depth != out[j].depth {
			return out[i].depth < out[j].depth
		}
		return out[i].relPath < out[j].relPath
	})
	return out
}

func matchesOfficialFileName(stem string, s Scene) (exactID, exactTitle, copyMatch bool) {
	exactID = strings.EqualFold(stem, s.ID)
	title := strings.TrimSpace(s.Title)
	exactTitle = title != "" && strings.EqualFold(strings.TrimSpace(stem), title)
	if !exactID && !exactTitle {
		stripped := stripSceneCopySuffix(stem)
		if stripped != "" {
			copyMatch = strings.EqualFold(stripped, s.ID) || (title != "" && strings.EqualFold(stripped, title))
		}
	}
	return exactID, exactTitle, copyMatch
}

func (st sceneStore) listFlexible(index sceneCatalog) (sceneCatalog, []Scene, error) {
	out, err := st.shell(listFlexibleScript(index.Scenes))
	if err != nil {
		return sceneCatalog{}, nil, err
	}
	builtinState := map[string]string{}
	partPresent := map[string]bool{}
	var files []deviceSceneFile
	var missingLegacy []string

	for _, rawLine := range strings.Split(strings.TrimSpace(out), "\n") {
		fields := strings.Fields(rawLine)
		if len(fields) == 0 {
			continue
		}
		switch fields[0] {
		case "builtin":
			if len(fields) == 3 && (fields[2] == "active" || fields[2] == "hidden") {
				builtinState[fields[1]] = fields[2]
			}
		case "part":
			if len(fields) == 2 {
				partPresent[fields[1]] = true
			}
		case "missing_legacy":
			if len(fields) == 2 && isValidDynamicSceneID(fields[1]) {
				missingLegacy = append(missingLegacy, fields[1])
			}
		case "file":
			if len(files) >= maxSceneScanFiles || len(fields) < 5 {
				continue
			}
			rel := decodeRelativeScenePath(fields[1])
			if rel == "" {
				continue
			}
			parts := strings.Split(rel, "/")
			base := parts[len(parts)-1]
			stem := base[:len(base)-len(".abscene")]
			depth := len(parts) - 1
			inCreators := depth >= 1 && strings.EqualFold(parts[0], creatorFolder)
			switch fields[2] {
			case "packed":
				if len(fields) != 5 {
					continue
				}
				sz, convErr := strconv.ParseInt(fields[3], 10, 64)
				if convErr != nil || sz <= 0 {
					continue
				}
				files = append(files, deviceSceneFile{
					relPath: rel, stem: stem, depth: depth, inCreators: inCreators,
					packed: true, size: sz, hdrB64: fields[4],
				})
			case "raw":
				if len(fields) != 6 || !sceneDigest.MatchString(fields[3]) {
					continue
				}
				sz, convErr := strconv.ParseInt(fields[4], 10, 64)
				if convErr != nil || sz <= 0 {
					continue
				}
				files = append(files, deviceSceneFile{
					relPath: rel, stem: stem, depth: depth, inCreators: inCreators,
					size: sz, hdrHash: fields[3], hasJSON: fields[5] == "1",
				})
			}
		}
	}

	scenes := append([]Scene(nil), index.Scenes...)
	officialIDs := make(map[string]bool, len(scenes))
	digestCounts := map[string]int{}
	for _, s := range scenes {
		officialIDs[s.ID] = true
		if s.External && sceneDigest.MatchString(s.SHA256) {
			digestCounts[s.SHA256]++
		}
	}

	officialOrdered := orderDeviceFiles(files, false)
	shaCache := map[string]string{}
	hashFile := func(rel string) (string, error) {
		if d, ok := shaCache[rel]; ok {
			return d, nil
		}
		hOut, hErr := st.shell("sha256sum " + shellQuote("./"+rel))
		if hErr != nil {
			return "", hErr
		}
		hFields := strings.Fields(hOut)
		if len(hFields) == 0 || !sceneDigest.MatchString(hFields[0]) {
			return "", errors.New("无法识别头显场景校验值")
		}
		shaCache[rel] = hFields[0]
		return hFields[0], nil
	}

	matchesOtherOfficial := func(stem, selfID string) bool {
		for _, other := range scenes {
			if !other.External || strings.EqualFold(other.ID, selfID) {
				continue
			}
			a, b, c := matchesOfficialFileName(stem, other)
			if a || b || c {
				return true
			}
		}
		return false
	}

	for i := range scenes {
		s := &scenes[i]
		if !s.External {
			stVal, ok := builtinState[s.ID]
			if !ok {
				return sceneCatalog{}, nil, errors.New("头显未返回完整的场景状态")
			}
			s.Installed = stVal == "active"
			continue
		}

		expectedBytes := s.Bytes
		expectedSHA := s.SHA256
		bestIdx := -1
		bestTier := 99
		for fi, f := range officialOrdered {
			if f.packed {
				continue
			}
			exactID, exactTitle, copyMatch := matchesOfficialFileName(f.stem, *s)
			if !exactID && !exactTitle && !copyMatch {
				continue
			}
			isUnityFS := f.hdrHash == unityFSHeaderSHA256 && f.size >= int64(len(unityFSMagic)) && f.size <= maxSceneBytes
			tier := 99
			if isUnityFS {
				switch {
				case exactID:
					tier = 1
				case exactTitle:
					tier = 2
				case copyMatch && !(f.hasJSON && isValidDynamicSceneID(f.stem) && !strings.EqualFold(f.stem, "catalog")):
					tier = 3
				}
			} else if exactID || exactTitle {
				tier = 5
			}
			if tier < bestTier {
				bestTier = tier
				bestIdx = fi
				if bestTier == 1 {
					break
				}
			}
		}

		if bestTier > 3 && expectedBytes > 0 && sceneDigest.MatchString(expectedSHA) && digestCounts[expectedSHA] == 1 {
			for fi, f := range officialOrdered {
				if f.packed || f.size != expectedBytes || f.hdrHash != unityFSHeaderSHA256 {
					continue
				}
				if f.hasJSON && isValidDynamicSceneID(f.stem) && !strings.EqualFold(f.stem, "catalog") {
					continue
				}
				if matchesOtherOfficial(f.stem, s.ID) {
					continue
				}
				d, hErr := hashFile(f.relPath)
				if hErr == nil && d == expectedSHA {
					bestIdx = fi
					bestTier = 4
					break
				}
			}
		}

		if bestIdx < 0 {
			if partPresent[s.ID] {
				s.Damaged = true
			}
			continue
		}

		chosen := officialOrdered[bestIdx]
		s.devicePath = chosen.relPath
		s.Bytes = chosen.size
		if chosen.hdrHash == unityFSHeaderSHA256 && chosen.size >= int64(len(unityFSMagic)) && chosen.size <= maxSceneBytes {
			d, hErr := hashFile(chosen.relPath)
			if hErr != nil {
				return sceneCatalog{}, nil, hErr
			}
			s.SHA256 = d
			s.Installed = true
			s.Damaged = false
		} else {
			s.Installed = false
			s.Damaged = true
		}
	}

	creatorOrdered := orderDeviceFiles(files, true)
	var creators []Scene
	seenCreators := map[string]int{}
	for _, f := range creatorOrdered {
		if len(creators) >= maxCreatorScenes {
			break
		}
		if f.packed {
			item := st.packedStatus(Scene{devicePath: f.relPath, External: true, Creator: true}, strconv.FormatInt(f.size, 10), f.hdrB64, index.Unity)
			if item.ID == "" || officialIDs[item.ID] {
				continue
			}
			if _, duplicate := seenCreators[item.ID]; duplicate {
				continue
			}
			seenCreators[item.ID] = len(creators)
			creators = append(creators, item)
			continue
		}
		if !f.hasJSON || !isValidDynamicSceneID(f.stem) || strings.EqualFold(f.stem, "catalog") || officialIDs[f.stem] {
			continue
		}
		if _, duplicate := seenCreators[f.stem]; duplicate {
			continue
		}
		jsonRel := f.relPath[:len(f.relPath)-len(".abscene")] + ".json"
		manifestRaw, mErr := st.shell("head -c 8193 " + shellQuote("./"+jsonRel))
		if mErr != nil {
			continue
		}
		spec, pErr := parseCreatorManifest([]byte(manifestRaw), f.stem, index.Unity)
		item := Scene{
			ID: f.stem, Title: f.stem, External: true, Creator: true,
			Bytes: f.size, devicePath: f.relPath, legacyPair: true,
		}
		if pErr == nil {
			item.Title = spec.Title
			item.Bytes = spec.Bytes
			d, hErr := hashFile(f.relPath)
			if hErr == nil {
				item.SHA256 = d
				item.Installed = f.hdrHash == unityFSHeaderSHA256 && f.size == spec.Bytes && d == spec.SHA256
			}
		}
		item.Damaged = !item.Installed
		seenCreators[item.ID] = len(creators)
		creators = append(creators, item)
	}

	sort.Strings(missingLegacy)
	for _, id := range missingLegacy {
		if len(creators) >= maxCreatorScenes {
			break
		}
		if officialIDs[id] {
			continue
		}
		if _, duplicate := seenCreators[id]; duplicate {
			continue
		}
		item := Scene{ID: id, Title: id, External: true, Creator: true, Damaged: true, legacyPair: true}
		if manifestRaw, mErr := st.shell("head -c 8193 " + creatorFolder + "/" + id + ".json"); mErr == nil {
			if spec, pErr := parseCreatorManifest([]byte(manifestRaw), id, index.Unity); pErr == nil {
				item.Title = spec.Title
				item.Bytes = spec.Bytes
			}
		}
		seenCreators[id] = len(creators)
		creators = append(creators, item)
	}

	scenes = append(scenes, creators...)
	return index, scenes, nil
}

func sha256File(path string) (string, []byte, error) {
	data, err := os.ReadFile(path)
	if err != nil {
		return "", nil, err
	}
	sum := sha256.Sum256(data)
	return hex.EncodeToString(sum[:]), data, nil
}

type localCatalogHint struct {
	byDigest map[string]string
}

func loadLocalCatalogHint(dir string) localCatalogHint {
	hint := localCatalogHint{byDigest: map[string]string{}}
	raw, err := os.ReadFile(filepath.Join(dir, "catalog.json"))
	if err != nil || len(raw) > 65536 {
		return hint
	}
	var idx sceneCatalog
	if json.Unmarshal(raw, &idx) != nil {
		return hint
	}
	for _, s := range idx.Scenes {
		if s.External && sceneID.MatchString(s.ID) && sceneDigest.MatchString(s.SHA256) {
			hint.byDigest[s.SHA256] = s.ID
		}
	}
	return hint
}

// Official UnityFS bundles have no embedded ID. Use the headset's catalog for
// localized names and known hashes, but keep accepting new builds by name.
func resolveOfficialScene(index sceneCatalog, byID map[string]Scene, fileName, digest string, hint localCatalogHint) (Scene, error) {
	stem := strings.TrimSuffix(fileName, filepath.Ext(fileName))
	stripped := stripSceneCopySuffix(stem)
	named, byFilename := byID[strings.ToLower(stem)]
	if (!byFilename || named.Creator) && stripped != "" && !strings.EqualFold(stripped, stem) {
		if alt, ok := byID[strings.ToLower(stripped)]; ok && !alt.Creator {
			named, byFilename = alt, true
		}
	}
	targetID := ""
	if byFilename && !named.Creator {
		targetID = named.ID
	}
	contentID := hint.byDigest[digest]
	for _, s := range index.Scenes {
		if s.Creator {
			continue
		}
		if !byFilename && (strings.EqualFold(strings.TrimSpace(s.Title), strings.TrimSpace(stem)) ||
			(stripped != "" && strings.EqualFold(strings.TrimSpace(s.Title), stripped))) {
			if targetID != "" && targetID != s.ID {
				return Scene{}, fmt.Errorf("多个官方场景名为「%s」，请使用场景 ID 作为文件名", stem)
			}
			targetID = s.ID
		}
		if s.External && s.SHA256 == digest {
			if contentID != "" && contentID != s.ID {
				return Scene{}, fmt.Errorf("「%s」的校验值对应多个场景，请核对场景包", fileName)
			}
			contentID = s.ID
		}
	}
	if targetID == "" {
		targetID = contentID
	} else if contentID != "" && contentID != targetID {
		otherName := contentID
		if other, ok := byID[contentID]; ok {
			otherName = other.Title
		}
		return Scene{}, fmt.Errorf("「%s」实际内容属于「%s」，请不要跨场景改名导入", fileName, otherName)
	}
	if s, ok := byID[targetID]; ok && !s.Creator {
		return s, nil
	}
	return Scene{}, fmt.Errorf("无法识别「%s」对应的场景。官方包请保留场景名称或 ID，旧版自制包请附带同名 JSON", fileName)
}

type importPlanItem struct {
	packed         *creatorPackage
	target         Scene
	bundlePath     string
	bundleDigest   string
	manifestPath   string
	manifestDigest string
	replacing      bool
}

func planAutoImports(index sceneCatalog, current []Scene, files []string, onSkipBuiltin func(string)) ([]importPlanItem, error) {
	byID := make(map[string]Scene, len(current))
	creatorCount := 0
	for _, s := range current {
		byID[s.ID] = s
		if s.Creator {
			creatorCount++
		}
	}
	localHints := map[string]localCatalogHint{}
	seenFiles := map[string]bool{}
	seenTargets := map[string]bool{}
	plan := make([]importPlanItem, 0, len(files))
	var skipped []string

	for _, rawPath := range files {
		trimmed := strings.TrimSpace(rawPath)
		if trimmed == "" {
			continue
		}
		abs, err := filepath.Abs(trimmed)
		if err != nil {
			return nil, err
		}
		normKey := strings.ToLower(abs)
		if seenFiles[normKey] {
			continue
		}
		seenFiles[normKey] = true

		fileName := filepath.Base(abs)
		ext := strings.ToLower(filepath.Ext(fileName))
		if ext != ".abscene" {
			return nil, fmt.Errorf("文件「%s」不是 .abscene 场景包", fileName)
		}
		digest, size, packed, err := inspectScene(abs, index.Unity)
		if err != nil {
			return nil, fmt.Errorf("「%s」%w", fileName, err)
		}

		base := strings.ToLower(strings.TrimSuffix(fileName, filepath.Ext(fileName)))
		dir := filepath.Dir(abs)

		var item importPlanItem
		item.bundlePath = abs
		item.bundleDigest = digest

		manifestPath := filepath.Join(dir, base+".json")
		hasSiblingManifest := false
		if base != "catalog" && isValidDynamicSceneID(base) {
			if info, statErr := os.Stat(manifestPath); statErr == nil && info.Mode().IsRegular() {
				hasSiblingManifest = true
			}
		}

		if packed != nil {
			spec := packed.spec
			prev, exists := byID[spec.ID]
			if exists && !prev.Creator {
				return nil, fmt.Errorf("场景 ID「%s」与内置/官方场景重名，请更换场景 ID", spec.ID)
			}
			item.packed = packed
			item.target = Scene{ID: spec.ID, Title: spec.Title, External: true, Creator: true, Bytes: size, SHA256: digest}
			item.replacing = exists && prev.Installed
		} else if creatorID.MatchString(base) || hasSiblingManifest {
			if existing, exists := byID[base]; exists && !existing.Creator {
				return nil, fmt.Errorf("场景 ID「%s」与内置/官方场景重名，请更换场景 ID", base)
			}
			mDigest, mRaw, mErr := sha256File(manifestPath)
			if mErr != nil {
				return nil, fmt.Errorf("旧版场景「%s」缺少同目录的 %s.json 说明文件", fileName, base)
			}
			spec, pErr := parseCreatorManifest(mRaw, base, index.Unity)
			if pErr != nil {
				return nil, pErr
			}
			if spec.Bytes != size || spec.SHA256 != digest {
				return nil, fmt.Errorf("动态场景「%s」与 %s.json 的校验值不一致", spec.Title, base)
			}
			prev, exists := byID[spec.ID]
			item.target = Scene{ID: spec.ID, Title: spec.Title, External: true, Creator: true, Bytes: size, SHA256: digest}
			item.manifestPath = manifestPath
			item.manifestDigest = mDigest
			item.replacing = exists && prev.Installed
		} else {
			hint, ok := localHints[dir]
			if !ok {
				hint = loadLocalCatalogHint(dir)
				localHints[dir] = hint
			}
			matched, err := resolveOfficialScene(index, byID, fileName, digest, hint)
			if err != nil {
				return nil, err
			}
			// The same venue can be bundled on one headset and external on another.
			// Leave built-ins (including hidden ones) untouched during batch imports.
			if !matched.External {
				skipped = append(skipped, matched.Title)
				continue
			}
			item.target = matched
			item.replacing = matched.Installed
		}

		if item.target.Creator {
			prev, exists := byID[item.target.ID]
			item.target.deviceFile, item.target.rootCopy, item.target.devicePath = prev.deviceFile, prev.rootCopy, prev.devicePath
			if !exists {
				creatorCount++
				if creatorCount > maxCreatorScenes {
					return nil, fmt.Errorf("头显最多支持 %d 个创作者场景，请减少本次选择或先移出不用的场景", maxCreatorScenes)
				}
			}
		}
		if seenTargets[item.target.ID] {
			return nil, fmt.Errorf("本次选择了多个指向「%s」的场景包，请去重后再导入", item.target.Title)
		}
		seenTargets[item.target.ID] = true
		plan = append(plan, item)
	}
	if len(plan) == 0 {
		if len(skipped) > 0 {
			return nil, fmt.Errorf("「%s」是内置场景，无需导入外置包", strings.Join(skipped, "」、「"))
		}
		return nil, errors.New("请至少选择一个 .abscene 场景包")
	}
	if onSkipBuiltin != nil {
		for _, title := range skipped {
			onSkipBuiltin(title)
		}
	}
	return plan, nil
}

func (st sceneStore) installOfficial(s Scene, absolute, digest string) error {
	// Keep the previous bundle intact until the USB copy has been rehashed.
	part := s.ID + ".part"
	err := st.push(absolute, part)
	if err == nil {
		_, err = st.shell("sum=$(sha256sum " + part + ") && [ \"${sum%% *}\" = " + digest + " ] && touch " + part + " && mv -f " + part + " " + s.shellPath())
	}
	if err != nil {
		_, _ = st.shell("rm -f " + part)
		return fmt.Errorf("传输或头显校验失败，请重新导入（%w）", err)
	}
	return nil
}

func (st sceneStore) installCreator(item importPlanItem) error {
	id := item.target.ID
	if _, err := st.shell("mkdir -p " + creatorFolder); err != nil {
		return fmt.Errorf("无法创建头显创作者场景目录（%w）", err)
	}
	bundlePart := creatorFolder + "/" + id + ".part"
	bundleFinal := creatorFolder + "/" + id + ".abscene"
	manifestPart := creatorFolder + "/" + id + ".json.part"
	manifestFinal := creatorFolder + "/" + id + ".json"

	// Keep the previous pair usable until both transfers have been verified.
	stage := func(local, part, digest string) error {
		if err := st.push(local, part); err != nil {
			return err
		}
		_, err := st.shell("sum=$(sha256sum " + part + ") && [ \"${sum%% *}\" = " + digest + " ] && touch " + part)
		return err
	}
	err := stage(item.bundlePath, bundlePart, item.bundleDigest)
	if err == nil {
		err = stage(item.manifestPath, manifestPart, item.manifestDigest)
	}
	if err == nil {
		_, err = st.shell("mv -f " + bundlePart + " " + bundleFinal + " && mv -f " + manifestPart + " " + manifestFinal)
	}
	if err == nil && (item.target.deviceFile != "" || (item.target.devicePath != "" && item.target.devicePath != bundleFinal)) {
		_, err = st.shell("rm -f " + item.target.shellPath())
	}
	if err != nil {
		_, _ = st.shell("rm -f " + bundlePart + " " + manifestPart)
		return fmt.Errorf("传输或校验「%s」旧版场景文件失败，请重新导入（%w）", item.target.Title, err)
	}
	return nil
}

func (st sceneStore) install(s Scene, path string) (string, error) {
	absolute, err := filepath.Abs(path)
	if err != nil {
		return "", err
	}
	digest, _, packed, err := inspectScene(absolute, "")
	if err != nil {
		return "", err
	}
	if packed != nil {
		return "", errors.New("创作者场景不能覆盖官方场景")
	}
	if err = st.installOfficial(s, absolute, digest); err != nil {
		return "", err
	}
	return digest, nil
}

func (st sceneStore) manage(change SceneChange) ([]Scene, error) {
	index, scenes, err := st.listFull()
	if err != nil || change.Action == ListScenes {
		return scenes, err
	}

	// Unified single-button batch/auto-identified import path.
	if change.Action == ImportScene && (len(change.Files) > 0 || (change.Expected.ID == "" && change.File != "")) {
		files := change.Files
		if len(files) == 0 {
			files = []string{change.File}
		}
		plan, err := planAutoImports(index, scenes, files, change.OnSkipBuiltin)
		if err != nil {
			return scenes, err
		}
		for i, item := range plan {
			if change.OnProgress != nil {
				change.OnProgress(i+1, len(plan), item.target.Title, item.replacing)
			}
			if item.packed != nil {
				err = st.installPacked(item, index.CreatorPackageVersion >= 1)
			} else if item.target.Creator {
				err = st.installCreator(item)
			} else {
				err = st.installOfficial(item.target, item.bundlePath, item.bundleDigest)
			}
			if err != nil {
				updated, _ := st.list()
				if updated != nil {
					return updated, err
				}
				return scenes, err
			}
		}
		updated, err := st.list()
		if err != nil {
			return nil, fmt.Errorf("无法确认结果，请刷新（%w）", err)
		}
		updatedByID := make(map[string]Scene, len(updated))
		for _, u := range updated {
			updatedByID[u.ID] = u
		}
		for _, item := range plan {
			u, ok := updatedByID[item.target.ID]
			if !ok || u.Damaged || !u.Installed || u.SHA256 != item.bundleDigest {
				return nil, fmt.Errorf("头显场景「%s」状态未按预期更新，请刷新", item.target.Title)
			}
		}
		return updated, nil
	}

	for _, s := range scenes {
		if s != change.Expected {
			continue
		}
		var installedDigest string
		switch {
		case change.Action == ImportScene && s.External && !s.Creator:
			installedDigest, err = st.install(s, change.File)
		case change.Action == RemoveScene && s.devicePath != "":
			if s.Creator {
				cmd := "rm -f " + s.shellPath()
				if s.legacyPair {
					jsonPath := s.devicePath[:len(s.devicePath)-len(".abscene")] + ".json"
					cmd += " " + shellQuote("./"+jsonPath)
				}
				if s.devicePath == creatorFolder+"/"+s.ID+".abscene" {
					cmd += " " + creatorFolder + "/" + s.ID + ".json " + creatorFolder + "/" + s.ID + ".part " + creatorFolder + "/" + s.ID + ".json.part"
				}
				_, err = st.shell(cmd)
			} else {
				_, err = st.shell("rm -f " + s.shellPath() + " " + s.ID + ".part")
			}
		case change.Action == RemoveScene && s.deviceFile != "":
			_, err = st.shell("rm -f " + s.shellPath())
		case change.Action == RemoveScene && s.Creator:
			_, err = st.shell("rm -f " + creatorFolder + "/" + s.ID + ".json " + s.shellPath() + " " + creatorFolder + "/" + s.ID + ".part " + creatorFolder + "/" + s.ID + ".json.part")
		case change.Action == RemoveScene && s.External && (s.Installed || s.Damaged):
			_, err = st.shell("rm -f " + s.shellPath() + " " + s.ID + ".part")
		case change.Action == RemoveScene && !s.External && s.Installed:
			_, err = st.shell("touch " + s.ID + ".hidden")
		case change.Action == RestoreScene && !s.External && !s.Installed:
			_, err = st.shell("rm -f " + s.ID + ".hidden")
		default:
			return nil, errors.New("该场景不支持此操作")
		}
		if err != nil {
			// A local validation error leaves the original list usable for a retry.
			if change.Action == ImportScene {
				return scenes, err
			}
			return nil, err
		}
		updated, err := st.list()
		if err != nil {
			return nil, fmt.Errorf("无法确认结果，请刷新（%w）", err)
		}
		if change.Action == RemoveScene && s.External {
			for _, item := range updated {
				if item.ID != s.ID {
					continue
				}
				if (item.Installed || item.Damaged) && item.shellPath() != s.shellPath() {
					return updated, fmt.Errorf("「%s」还有同一 ID 的其他文件，请核对后再操作", s.Title)
				}
				if s.Creator {
					return nil, errors.New("头显场景状态未按预期更新，请刷新")
				}
			}
			if s.Creator {
				return updated, nil
			}
		}
		for _, item := range updated {
			if item.ID != s.ID || item.Damaged || item.Installed != (change.Action != RemoveScene) {
				continue
			}
			if change.Action == ImportScene && item.SHA256 != installedDigest {
				continue
			}
			return updated, nil
		}
		return nil, errors.New("头显场景状态未按预期更新，请刷新")
	}
	return nil, errors.New("场景信息已变化，请先刷新")
}
