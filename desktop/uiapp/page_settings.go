package uiapp

import (
	"context"
	"fmt"
	"slices"
	"strings"
	"time"

	"github.com/egoist/mygo/ui"

	"ab-player-desktop/internal/adb"
	"ab-player-desktop/internal/bootstrap"
	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/embedded"
	"ab-player-desktop/internal/syncpush"
)

const settingsDebounce = 450 * time.Millisecond

type settingsDraft struct {
	field, value string
	saveAt       time.Time
}

func (a *App) commitDraftLocked() {
	d := a.draft
	a.draft = settingsDraft{}
	switch d.field {
	case "set-repo":
		if a.settings.GitHubRepo == d.value {
			return
		}
		a.settings.GitHubRepo = d.value
		a.releaseInfo, a.releaseErr = nil, ""
		a.settings.LastUpdateCheck = 0
		a.desktopUpdateDismissed = false
	case "set-ext-name":
		val := strings.TrimSpace(d.value)
		if a.settings.ExternalSource.Name == val {
			return
		}
		a.settings.ExternalSource.Name = val
	case "set-ext-origin":
		val := strings.TrimRight(strings.TrimSpace(d.value), "/")
		if norm, ok := syncpush.ValidateExternalOrigin(val); ok {
			val = norm
		}
		if a.settings.ExternalSource.Origin == val {
			return
		}
		a.settings.ExternalSource.Origin = val
		a.settings.ExternalSource.Dialect = config.NormalizeExternalDialect(a.settings.ExternalSource.Dialect)
		a.settings.ExternalSource.AuthMode = config.NormalizeExternalAuthMode(a.settings.ExternalSource.AuthMode)
		if val != "" && !strings.EqualFold(a.extSourceSecret.Origin, val) {
			a.extSourceSecret = syncpush.ExternalSourceSecret{}
		}
		a.extProbeStatus = ""
		a.extProbeOK = false
	default:
		return
	}
	a.saveAsyncLocked()
}

// Keep text edits outside live settings. The UI clock schedules one idle save
// without timer goroutines racing a focus change or window shutdown.
func (a *App) editSetting(key, value string, changed, commit bool, now time.Time) time.Duration {
	a.mu.Lock()
	defer a.mu.Unlock()
	if changed {
		if a.draft.field != key {
			a.commitDraftLocked()
		}
		a.draft = settingsDraft{field: key, value: value, saveAt: now.Add(settingsDebounce)}
	}
	if a.draft.field != key {
		return 0
	}
	if commit || !a.draft.saveAt.After(now) {
		a.commitDraftLocked()
		return 0
	}
	return a.draft.saveAt.Sub(now)
}

func (a *App) settingInput(c *ui.Context, key, value, placeholder string) {
	a.mu.Lock()
	if a.draft.field == key {
		value = a.draft.value
	}
	a.mu.Unlock()
	input := ui.TextInput(c.Key(key), &value).Grow(1).Placeholder(placeholder)
	if delay := a.editSetting(key, value, input.Changed(), input.Submitted() || !input.Focused(), c.Now()); delay > 0 {
		c.After(delay)
	}
}

// renderSettingsOverlay presents the settings sheet (opened from the top-right
// gear) with zero main-thread syscalls.
func (a *App) renderSettingsOverlay(c *ui.Context, pal Palette) {
	a.mu.Lock()
	cfg := a.settings
	lans := a.lanAddrs
	advanced := a.settingsAdvanced
	activeIP := a.activeLANIPLocked()
	canQuit := a.quitHandler != nil && !cfg.Staging()
	a.mu.Unlock()

	_, h := c.Size()
	var saveAndClose bool
	open := true
	ui.DialogBase(c, &open, func(backdrop, panel ui.Element) {
		backdrop.Background(pal.ModalScrim)
		panel.Label("连接设置")
		// Focused buttons also show tooltips. Let the sheet own Escape
		// before the tooltip's overlay shortcut can consume it.
		if panel.Shortcut(0, ui.KeyEscape) {
			open = false
		}
		sheet := ui.Column(c.Key("settings-sheet")).
			Width(620).
			Height(min(float32(566), h-32)).
			Radius(20).
			Padding(18, 20).
			Gap(12).
			Background(pal.ModalBg).
			Border(1, pal.DockBorder)

		sheet.Children(func() {
			// Header
			ui.Row(c).FillWidth().AlignItems(ui.Center).Children(func() {
				ui.Text(c, "设置").FontSize(14).FontWeight(600).TextColor(pal.TextPrimary)
				ui.Spacer(c)
				if iconGhostButton(c, "set-close", pal, iconClose, "关闭设置", pal.TextPrimary, false) {
					open = false
				}
			})

			ui.Box(c).FillWidth().Height(1).Background(pal.Divider)

			ui.Scroll(c.Key("set-scroll")).Grow(1).FillWidth().Scrollbars(false).Children(func() {
				ui.Column(c).FillWidth().Gap(12).Children(func() {
					a.renderStorage(c, pal, false)
					if cfg.Staging() {
						ui.Text(c, "隔离验收使用独立服务目录和端口，连接设置已锁定").FontSize(12).TextColor(pal.TextMuted)
						return
					}
					a.renderRuntimeStorage(c, pal, cfg)
					a.renderMirrorSettings(c, pal, cfg)
					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
						ui.Text(c, "更新仓库").Width(82).FontSize(12).TextColor(pal.TextMuted)
						a.settingInput(c, "set-repo", cfg.GitHubRepo, config.DefaultReleaseRepo)
					})

					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
						ui.Text(c, "同步网卡").Width(82).FontSize(12).TextColor(pal.TextMuted)
						choices := []string{"自动选择"}
						pinned := cfg.PinnedLAN(lans)
						selected := choices[0]
						for _, la := range lans {
							lbl := la.IP + " · " + la.Interface
							if la.Virtual {
								lbl += " (虚拟)"
							}
							choices = append(choices, lbl)
							if la == pinned {
								selected = lbl
							}
						}
						if pinned.IP == "" {
							if activeIP == "127.0.0.1" {
								selected = "等待局域网连接"
							} else if cfg.PreferredLAN != "" {
								selected = "指定网卡离线，暂用 " + activeIP
							} else {
								choices[0] += " · " + activeIP
								selected = choices[0]
							}
						}
						if ui.Select(c.Key("sync-lan"), &selected, choices).Grow(1).Changed() {
							var pick config.LANAddress
							if i := slices.Index(choices, selected); i > 0 {
								pick = lans[i-1]
							}
							a.mu.Lock()
							a.settings.PreferredLAN, a.settings.PreferredAdapter = pick.IP, pick.AdapterID
							a.mu.Unlock()
							a.saveSettings()
						}
					})
					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
						ui.Text(c, "关闭行为").Width(82).FontSize(12).TextColor(pal.TextMuted)
						ct := cfg.CloseToTray
						if ui.Switch(c.Key("close-to-tray"), &ct).Label("关闭窗口时最小化到托盘").Changed() {
							a.mu.Lock()
							a.settings.CloseToTray = ct
							a.mu.Unlock()
							a.saveSettings()
						}
						ui.Text(c, "点右上角 × 时隐藏到系统托盘，保持后台服务运行").Grow(1).FontSize(11.5).TextColor(pal.TextSecondary).SingleLine()
					})
					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
						ui.Text(c, "首次引导").Width(82).FontSize(12).TextColor(pal.TextMuted)
						ui.Text(c, "重新走一遍连接头显、安装和同步").Grow(1).FontSize(11.5).TextColor(pal.TextSecondary)
						if pillButton(c, "rerun-onboarding", pal, iconRefresh, "重新运行", false, false) {
							a.restartOnboarding()
						}
					})
					if advancedToggle(c, pal, "settings-advanced", advanced) {
						a.mu.Lock()
						a.commitDraftLocked()
						a.settingsAdvanced = !a.settingsAdvanced
						nowAdv := a.settingsAdvanced
						needRefresh := nowAdv && a.primaryDeviceLocked() != nil && a.extProvidersSerial != a.primaryDeviceLocked().Serial
						a.mu.Unlock()
						if needRefresh {
							a.RefreshInstalledProviders()
						}
						a.invalidate()
					}
					if advanced {
						ui.Text(c, "官方源优先使用环境变量，其次使用 Windows 系统代理").FontSize(12).TextColor(pal.TextMuted)
						for _, env := range []struct{ name, label string }{{"avm", "AVM 片匣"}, {"spatial", "PC 3D 转换"}} {
							rt := a.runtimeManager.ServiceStatus(env.name)
							status := rt.Stage
							if rt.Active {
								status = "准备环境"
							} else if status == "" {
								status = "未检测"
							}
							ui.Text(c, env.label+" Python · "+status).FontSize(11.5).TextColor(pal.TextSecondary).Tooltip(rt.Error)
						}
						if !embedded.HasServices() {
							a.renderDirRow(c, "dir-spatial", pal, "3D 转换源码", cfg.SpatialDir, func(p string) {
								a.mu.Lock()
								a.settings.SpatialDir = p
								a.mu.Unlock()
							})
							a.renderDirRow(c, "dir-avm", pal, "AVM 源码", cfg.AvmDir, func(p string) {
								a.mu.Lock()
								a.settings.AvmDir = p
								a.clearAvmInfoLocked()
								a.avmOnline = false
								a.avmMovies = nil
								a.manualAvmToken = ""
								a.mu.Unlock()
							})
						}
						a.renderDirRow(c, "dir-abp", pal, "APK 工程", cfg.ABPlayerDir, func(p string) {
							a.mu.Lock()
							a.settings.ABPlayerDir = p
							a.mu.Unlock()
						})
						a.renderExternalSourceSettings(c, pal, cfg)
					}
					a.renderRemoteMediaSettings(c, pal, cfg)
				})
			})

			ui.Box(c).FillWidth().Height(1).Background(pal.Divider)
			ui.Row(c.Key("settings-footer")).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
				if cfg.Staging() {
					ui.Text(c, "隔离验收模式下设置已锁定").FontSize(11.5).TextColor(pal.TextMuted)
					ui.Spacer(c)
					if pillButton(c, "set-save", pal, nil, "关闭", false, false) {
						open = false
					}
					return
				}
				ui.Text(c, "选项变更会自动生效，点击保存可立即确认并关闭").FontSize(11.5).TextColor(pal.TextMuted)
				ui.Spacer(c)
				if canQuit && pillButton(c, "set-quit", pal, iconPower, "完全退出", false, false) {
					open = false
					a.RequestQuit()
				}
				if pillButton(c, "set-save", pal, iconCheck, "保存", true, false) {
					saveAndClose = true
					open = false
				}
			})
		})
	})
	if saveAndClose {
		a.mu.Lock()
		a.commitDraftLocked()
		secretErr := a.commitExternalSecretLocked()
		a.settingsOpen = false
		a.mu.Unlock()
		a.saveSettings()
		if secretErr != nil {
			a.setNotice("err", "设置已保存，但外部源凭据加密写入失败")
		} else {
			a.setNotice("ok", "设置已保存")
		}
	} else if !open {
		a.mu.Lock()
		a.commitDraftLocked()
		_ = a.commitExternalSecretLocked()
		a.settingsOpen = false
		a.mu.Unlock()
		a.invalidate()
	}
}

func (a *App) renderMirrorSettings(c *ui.Context, pal Palette, cfg config.Settings) {
	save := func() {
		a.applyMirrorSettings(cfg.DownloadMirror, cfg.WheelMirror, cfg.PyPIMirror)
	}
	ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(12).Children(func() {
		if ui.Switch(c.Key("download-mirror"), &cfg.DownloadMirror).Label("下载镜像").Changed() {
			save()
		}
		ui.Text(c, "下载镜像").FontSize(12).TextColor(pal.TextPrimary)
		ui.Text(c, "镜像直连，无代理时默认开启；下载慢或缺包时可换源或关闭镜像。").
			FontSize(11.5).TextColor(pal.TextMuted)
	})
	if !cfg.DownloadMirror {
		return
	}
	picker := func(label string, sites bootstrap.MirrorSites, host *string) {
		current := sites.Selected(*host)
		ui.Row(c.Key("mirror-" + label)).FillWidth().AlignItems(ui.Center).Gap(6).Children(func() {
			ui.Text(c, label).Width(82).FontSize(12).TextColor(pal.TextMuted)
			for _, site := range sites {
				if pillButton(c, label+"-"+site.Host, pal, nil, site.Label, site == current, false) && site != current {
					*host = site.Host
					save()
				}
			}
		})
	}
	picker("PyTorch", bootstrap.WheelMirrors, &cfg.WheelMirror)
	picker("PyPI", bootstrap.PyPIMirrors, &cfg.PyPIMirror)
	ui.Text(c, "切换后立即生效：正在进行的 PyPI 依赖安装会自动重连新源，PyTorch 从下个分段切换；GitHub 更新线路不变。").
		FontSize(11.5).TextColor(pal.TextMuted)
}

func advancedToggle(c *ui.Context, pal Palette, key string, expanded bool) bool {
	label := "展开高级选项"
	if expanded {
		label = "收起高级选项"
	}
	return pillButton(c, key, pal, iconGear, label, false, false)
}

func (a *App) renderDirRow(c *ui.Context, key string, pal Palette, label, val string, onSet func(string)) {
	ui.Row(c.Key(key)).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
		ui.Text(c, label).Width(82).FontSize(12).TextColor(pal.TextMuted)
		disp := val
		if disp == "" {
			disp = "未检测到"
		}
		ui.Row(c).Grow(1).Height(29).Padding(0, 10).Radius(9).Background(pal.SubtleBg).Border(1, pal.CardBorder).
			AlignItems(ui.Center).Children(func() {
			ui.Text(c, disp).FontSize(11.5).TextColor(pal.TextSecondary).SingleLine().Tooltip(disp)
		})
		if pillButton(c, key+"-pick", pal, iconFolder, "选择", false, false) {
			a.PickDirectory("选择 "+label, onSet)
		}
	})
}

func (a *App) commitExternalSecretLocked() error {
	draft := strings.TrimSpace(a.extDraftSecret)
	if draft == "" {
		return nil
	}
	origin, ok := syncpush.ValidateExternalOrigin(a.settings.ExternalSource.Origin)
	if !ok {
		return nil
	}
	if err := syncpush.SaveExternalSourceSecret(origin, draft); err != nil {
		return err
	}
	a.extSourceSecret = syncpush.ExternalSourceSecret{Origin: origin, Secret: draft, UpdatedAt: time.Now()}
	a.extDraftSecret = ""
	return nil
}

func (a *App) probeExternalSource() {
	a.mu.Lock()
	if a.extProbeBusy {
		a.mu.Unlock()
		return
	}
	a.commitDraftLocked()
	_ = a.commitExternalSecretLocked()
	origin := strings.TrimSpace(a.settings.ExternalSource.Origin)
	mode := config.NormalizeExternalAuthMode(a.settings.ExternalSource.AuthMode)
	norm, _ := syncpush.ValidateExternalOrigin(origin)
	secret := a.resolvedExternalSecretLocked(norm)
	a.extProbeBusy = true
	a.extProbeOK = false
	a.extProbeStatus = "正在连接并验证…"
	a.mu.Unlock()
	a.invalidate()

	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 8*time.Second)
		defer cancel()
		ver, err := syncpush.ProbeExternalSource(ctx, origin, mode, secret)
		a.mu.Lock()
		a.extProbeBusy = false
		if err != nil {
			a.extProbeOK = false
			a.extProbeStatus = err.Error()
		} else {
			a.extProbeOK = true
			a.extProbeStatus = "连接成功 · 协议 " + ver
		}
		a.mu.Unlock()
		a.invalidate()
	}()
}

func (a *App) clearExternalSource() {
	_ = syncpush.ClearExternalSourceSecret()
	a.mu.Lock()
	if a.draft.field == "set-ext-name" || a.draft.field == "set-ext-origin" {
		a.draft = settingsDraft{}
	}
	a.settings.ExternalSource = config.ExternalSourceConfig{}
	a.settings.PushExternal = false
	a.extSourceSecret = syncpush.ExternalSourceSecret{}
	a.extDraftSecret = ""
	a.extProbeOK = false
	a.extProbeStatus = ""
	a.mu.Unlock()
	a.saveSettings()
	a.setNotice("info", "已清除桌面端外部媒体源配置")
}

func (a *App) renderExternalSourceSettings(c *ui.Context, pal Palette, cfg config.Settings) {
	a.mu.Lock()
	draftSec := a.extDraftSecret
	savedSecOrigin := a.extSourceSecret.Origin
	hasSavedSec := a.extSourceSecret.Secret != ""
	probeBusy := a.extProbeBusy
	probeOK := a.extProbeOK
	probeStatus := a.extProbeStatus
	questOn := a.primaryDeviceLocked() != nil
	pushBusy := a.pushBusy
	apkBusy := a.apkBusy
	pluginBusy := a.extPluginBusy
	pluginOK := a.extPluginOK
	pluginStatus := a.pluginStatusLocked(c)
	providers := append([]adb.InstalledProvider(nil), a.extProviders...)
	providersBusy := a.extProvidersBusy
	providersErr := a.extProvidersErr
	a.mu.Unlock()

	ext := cfg.ExternalSource
	authMode := config.NormalizeExternalAuthMode(ext.AuthMode)
	normOrigin, originValid := syncpush.ValidateExternalOrigin(ext.Origin)
	hasScopedSec := hasSavedSec && originValid && strings.EqualFold(savedSecOrigin, normOrigin)

	ui.Box(c).FillWidth().Height(1).Background(pal.Divider)
	ui.Column(c.Key("set-ext-section")).FillWidth().Gap(8).Children(func() {
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
			ui.Text(c, "开发者 · 外部媒体源").FontSize(12.5).FontWeight(600).TextColor(pal.TextPrimary)
			ui.Text(c, "tvcore-1 HTTP 协议").FontSize(11).TextColor(pal.TextMuted)
			ui.Spacer(c)
			pe := cfg.PushExternal
			if ui.Switch(c.Key("sw-push-ext"), &pe).Label("随配对同步").Disabled(!originValid).Changed() {
				a.mu.Lock()
				a.settings.PushExternal = pe
				a.mu.Unlock()
				a.saveSettings()
			}
		})
		ui.Text(c, "仅向头显同步外部服务的地址与鉴权凭据（凭据经本机加密保存）。外部服务的安装、运行与更新均由用户自行管理；同步后头显侧栏将显示独立的「第三方源」页面。").
			FontSize(11.5).TextColor(pal.TextSecondary)

		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
			ui.Text(c, "显示名称").Width(82).FontSize(12).TextColor(pal.TextMuted)
			a.settingInput(c, "set-ext-name", ext.Name, "第三方源（可选）")
		})
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
			ui.Text(c, "服务地址").Width(82).FontSize(12).TextColor(pal.TextMuted)
			a.settingInput(c, "set-ext-origin", ext.Origin, "http://192.168.1.10:8080")
		})
		if ext.Origin != "" && !originValid {
			ui.Text(c, "地址格式无效，请仅填写 http(s)://主机:端口").FontSize(11).TextColor(pal.StatusWarn)
		} else if originValid && syncpush.IsLoopbackOrigin(normOrigin) {
			ui.Text(c, "提示：127.0.0.1 / localhost 仅在配置 adb reverse 时可供头显访问；局域网请填电脑或 NAS 的 IP。").
				FontSize(11).TextColor(pal.TextMuted)
		}

		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
			ui.Text(c, "鉴权方式").Width(82).FontSize(12).TextColor(pal.TextMuted)
			for _, opt := range []struct{ id, label string }{
				{"password", "口令登录"},
				{"bearer", "Bearer Token"},
				{"none", "无鉴权"},
			} {
				if pillButton(c, "ext-auth-"+opt.id, pal, nil, opt.label, authMode == opt.id, false) && authMode != opt.id {
					a.mu.Lock()
					a.settings.ExternalSource.AuthMode = opt.id
					a.extProbeStatus = ""
					a.extProbeOK = false
					a.mu.Unlock()
					a.saveSettings()
				}
			}
		})

		if authMode != "none" {
			ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
				lbl := "访问口令"
				ph := "输入外部服务访问口令"
				if authMode == "bearer" {
					lbl = "访问令牌"
					ph = "输入 Bearer Token"
				}
				if hasScopedSec {
					ph = "已加密保存（留空沿用）"
				}
				ui.Text(c, lbl).Width(82).FontSize(12).TextColor(pal.TextMuted)
				sec := draftSec
				inp := ui.TextInput(c.Key("set-ext-secret"), &sec).Password().Grow(1).Placeholder(ph)
				if inp.Changed() {
					a.mu.Lock()
					a.extDraftSecret = sec
					a.extProbeStatus = ""
					a.extProbeOK = false
					a.mu.Unlock()
				}
				if inp.Submitted() || (!inp.Focused() && strings.TrimSpace(sec) != "") {
					a.mu.Lock()
					_ = a.commitExternalSecretLocked()
					a.mu.Unlock()
				}
			})
		}

		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
			if pillButton(c, "ext-probe", pal, iconRefresh, "测试连接", false, !originValid || probeBusy) {
				a.probeExternalSource()
			}
			syncReady := originValid && (authMode == "none" || hasScopedSec || strings.TrimSpace(draftSec) != "")
			if pillButton(c, "ext-sync-now", pal, iconSync, "同步到头显", true, !questOn || !syncReady || pushBusy || apkBusy || pluginBusy) {
				a.mu.Lock()
				a.commitDraftLocked()
				_ = a.commitExternalSecretLocked()
				a.settings.PushExternal = true
				a.saveAsyncLocked()
				a.settingsOpen = false
				a.mu.Unlock()
				a.beginPairing("external")
			}
			if ext.Origin != "" || ext.Name != "" || hasSavedSec || draftSec != "" {
				if pillButton(c, "ext-clear", pal, iconTrash, "清除", false, pushBusy) {
					a.clearExternalSource()
				}
			}
			if probeStatus != "" {
				col := pal.TextMuted
				if probeOK {
					col = pal.StatusOK
				} else if !probeBusy {
					col = pal.StatusWarn
				}
				ui.Text(c, probeStatus).Grow(1).FontSize(11.5).TextColor(col).SingleLine().Tooltip(probeStatus)
			}
		})

		ui.Box(c).FillWidth().Height(1).Background(pal.Divider)
		ui.Column(c.Key("set-ext-plugins")).FillWidth().Gap(6).Children(func() {
			ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
				ui.Text(c, "本机独立插件 APK").FontSize(12).FontWeight(600).TextColor(pal.TextPrimary)
				ui.Text(c, "脱离 PC · Bound Service").FontSize(11).TextColor(pal.TextMuted)
			})
			ui.Text(c, "安装实现 com.abplayer.action.MEDIA_PROVIDER 契约的独立插件 APK（仅放行声明导出服务的非主包，不会覆盖或修改主应用；安装后可脱离电脑运行）。").
				FontSize(11.5).TextColor(pal.TextSecondary)
			ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
				if pillButton(c, "ext-plugin-install", pal, iconPlus, "选择并安装插件 APK", false, !questOn || apkBusy || pushBusy || pluginBusy || cfg.Staging()) {
					a.PickProviderAPKAndInstall()
				}
				if pillButton(c, "ext-plugin-refresh", pal, iconRefresh, "刷新已装插件", false, !questOn || providersBusy || pluginBusy || cfg.Staging()) {
					a.RefreshInstalledProviders()
				}
				if pluginStatus != "" {
					pCol := pal.TextMuted
					if pluginOK {
						pCol = pal.StatusOK
					} else if !pluginBusy {
						pCol = pal.StatusWarn
					}
					ui.Text(c, pluginStatus).Grow(1).FontSize(11.5).TextColor(pCol).SingleLine().Tooltip(pluginStatus)
				}
			})
			switch {
			case !questOn:
				ui.Text(c, "请先通过 USB 数据线连接头显以管理插件 APK 或进行跨屏登录（登录一次后可拔线长期使用）。").FontSize(11.5).TextColor(pal.TextMuted)
			case providersBusy && len(providers) == 0:
				ui.Text(c, "正在读取头显已安装插件…").FontSize(11.5).TextColor(pal.TextMuted)
			case providersErr != "":
				ui.Text(c, providersErr).FontSize(11.5).TextColor(pal.StatusWarn)
			case len(providers) == 0:
				ui.Text(c, "头显尚未安装第三方媒体源插件 APK").FontSize(11.5).TextColor(pal.TextMuted)
			default:
				for i, p := range providers {
					prov := p
					ui.Row(c.Key(fmt.Sprintf("ext-prov-%d-%s", i, prov.Package))).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
						ui.Text(c, prov.Label).FontSize(12).FontWeight(500).TextColor(pal.TextPrimary).SingleLine()
						meta := prov.Package + " · " + prov.Dialect
						if prov.VersionCode > 0 {
							meta = fmt.Sprintf("%s · v%s (%d) · %s", prov.Package, prov.VersionName, prov.VersionCode, prov.Dialect)
						}
						ui.Text(c, meta).Grow(1).FontSize(11).TextColor(pal.TextMuted).SingleLine().Tooltip(prov.ServiceName)
						if prov.AuthActivity != "" {
							if pillButton(c, fmt.Sprintf("ext-prov-auth-%s", prov.Package), pal, iconExternal, "打开登录", false, apkBusy || pushBusy || pluginBusy || cfg.Staging()) {
								a.OpenProviderAuth(prov.Package, prov.Label)
							}
						}
						if pillButton(c, fmt.Sprintf("ext-prov-rm-%s", prov.Package), pal, iconTrash, "卸载", false, apkBusy || pushBusy || pluginBusy || cfg.Staging()) {
							a.UninstallProvider(prov.Package, prov.Label)
						}
					})
				}
			}
		})
	})
}
