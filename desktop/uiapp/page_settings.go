package uiapp

import (
	"fmt"
	"time"

	"github.com/egoist/mygo/ui"

	"ab-player-desktop/internal/bootstrap"
	"ab-player-desktop/internal/config"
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
	activeIP := config.BestLANIPFrom(lans, cfg.PreferredLAN)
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
						if config.IsPicoTest() {
							ui.Text(c, "PICO 测试版仅支持本地更新").FontSize(12).TextColor(pal.TextMuted)
						} else {
							ui.Text(c, "更新仓库").Width(82).FontSize(12).TextColor(pal.TextMuted)
							a.settingInput(c, "set-repo", cfg.GitHubRepo, config.DefaultReleaseRepo)
						}
					})

					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
						ui.Text(c, "同步网卡").Width(82).FontSize(12).TextColor(pal.TextMuted)
						for i, la := range lans {
							if i >= 3 {
								break
							}
							sel := la.IP == activeIP
							lbl := la.IP
							if la.Virtual {
								lbl += " (虚拟)"
							}
							if pillButton(c, fmt.Sprintf("lan-%d", i), pal, nil, lbl, sel, false) {
								a.mu.Lock()
								a.settings.PreferredLAN = la.IP
								a.mu.Unlock()
								a.saveSettings()
							}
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
						a.mu.Unlock()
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
						a.renderDirRow(c, "dir-spatial", pal, "PC 3D 转换", cfg.SpatialDir, func(p string) {
							a.mu.Lock()
							a.settings.SpatialDir = p
							a.mu.Unlock()
						})
						a.renderDirRow(c, "dir-avm", pal, "AVM 片匣", cfg.AvmDir, func(p string) {
							a.mu.Lock()
							a.settings.AvmDir = p
							a.clearAvmInfoLocked()
							a.avmOnline = false
							a.avmMovies = nil
							a.manualAvmToken = ""
							a.mu.Unlock()
						})
						a.renderDirRow(c, "dir-abp", pal, "APK 工程", cfg.ABPlayerDir, func(p string) {
							a.mu.Lock()
							a.settings.ABPlayerDir = p
							a.mu.Unlock()
						})
					}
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
		a.settingsOpen = false
		a.mu.Unlock()
		a.saveSettings()
		a.setNotice("ok", "设置已保存")
	} else if !open {
		a.mu.Lock()
		a.commitDraftLocked()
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
