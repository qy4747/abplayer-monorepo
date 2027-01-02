package uiapp

import (
	"fmt"
	"strings"

	"github.com/egoist/mygo/ui"

	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/service"
	"ab-player-desktop/internal/spatial"
)

func (a *App) renderModelsPage(c *ui.Context, pal Palette) {
	a.mu.Lock()
	online := a.spatialOnline
	avmOnline := a.avmOnline
	health := a.spatialHealth
	port := a.settings.SpatialPort
	firstRun := !a.settings.StorageConfirmed
	tools := a.tools
	power := a.powerLocked(TabSpatial)
	showLogs := a.showSpatialLogs
	encoding := a.queue.animating
	mode := a.jobMode
	pico := a.outputProfileLocked() == "pico_space_pro"
	model := a.pairedModelLocked()
	if d := a.primaryDeviceLocked(); d != nil {
		model = d.PicoModel()
	}
	submitQuality := a.submitQuality
	if submitQuality != "fast" && submitQuality != "quality" {
		submitQuality = "quality"
	}
	profile := config.NormalizeGpuProfile(a.settings.GpuProfile)
	photo := config.NormalizePhotoModel(a.settings.PhotoModel)
	profilePending := a.gpuProfilePending
	hasActiveJobs := a.hasActiveSpatialJobsLocked()
	ytdlpBusy := a.ytdlpBusy
	ytdlpStatus := a.ytdlpStatus
	a.mu.Unlock()

	managed := a.spatialManagedRunning()
	rtSpatial := a.runtimeManager.ServiceStatus("spatial")
	rtGlobal := a.runtimeManager.Status()
	spatialRtActive := rtSpatial.Active
	models := a.spatialManager.Models()

	ui.Scroll(c.Key("models-scroll")).Fill().Scrollbars(false).Children(func() {
		ui.Column(c.Key("page-models")).FillWidth().Gap(14).Padding(0, 0, 56, 0).Children(func() {
			renderPageHeader(c, pal, "models-head", "3D 转换", "用电脑显卡实时边转边看，或生成适合当前头显的离线 3D 缓存", func() {
				ui.Row(c).AlignItems(ui.Center).Gap(8).Padding(5, 8, 5, 12).Radius(10).Background(pal.Card).Border(1, pal.CardBorder).Children(func() {
					statusDot(c, pal, power.stage == "就绪", power.locked)
					ui.Text(c, fmt.Sprintf(":%d · %s", port, power.stage)).FontSize(12).FontWeight(500).TextColor(pal.TextSecondary).SingleLine()
					if sizedPillButton(c, "models-power", pal, iconPower, power.button, !power.running, power.locked, 28, 11, 12) {
						a.toggleService(TabSpatial, power)
					}
				})
			})

			// Top Spatial 3D Engine card
			surfaceCard(c.Key("models-engine-bar"), pal, 12, 16, 18).FillWidth().Gap(12).Children(func() {
				ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(14).Children(func() {
					drawWaveform(c, "spatial-wave", pal, online && encoding, pal.Accent)
					ui.Column(c).Grow(1).Gap(3).Children(func() {
						ui.Text(c, "显卡与转换引擎").FontSize(14).FontWeight(600).TextColor(pal.TextPrimary)
						sub := "请先启动电脑共享服务（PC 文件夹 / AVM 片匣）"
						color := pal.TextSecondary
						switch {
						case online || health.EngineState != "":
							sub = strings.TrimSpace(health.GPU + " · " + health.Pipeline)
							if sub == "·" || sub == "" {
								sub = "服务在线"
							}
							if name := health.Capabilities.ActiveSubtitleModel; name != "" {
								sub += " · 字幕 " + name
							}
						case spatialRtActive:
							sub = "正在准备 PC 3D 转换运行环境…"
							if rtGlobal.Active && rtGlobal.Stage != "" {
								sub = rtGlobal.Stage
							}
						case power.locked:
							sub = "3D 转换服务" + power.stage + "…"
						case avmOnline:
							sub = "电脑共享服务已就绪，点击右侧「启动」开启 PC 3D 转换"
						}
						if online && health.ConversionError != "" {
							sub, color = health.ConversionError, pal.StatusErr
						} else if power.detail != "" {
							sub, color = power.detail, pal.StatusErr
						}
						ui.Text(c, sub).FontSize(12).TextColor(color).SingleLine().Tooltip(sub)
					})
				})
				if online || health.EngineState != "" || power.running {
					a.renderGpuProfileRow(c, pal, health, profile, profilePending)
				} else {
					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
						ui.Text(c, "实时 3D 效果").Width(86).FontSize(12.5).TextColor(pal.TextSecondary)
						a.renderGpuProfilePills(c, pal, profile)
						ui.Spacer(c)
						ui.Text(c, "实时边转边看时生效 · 启动后识别显卡").FontSize(11.5).TextColor(pal.TextMuted)
					})
				}
				rtNote := "实时边转边看：最高每眼 1080P（3840×1080）· 28 Mbps，60fps 自动降级保流畅"
				if pico {
					rtNote = model + " 实时转换会先测速，再从每眼 4K 起逐档选择。实际分辨率见下方任务。"
				}
				ui.Text(c, rtNote).FontSize(11.5).TextColor(pal.TextMuted).SingleLine().Tooltip(rtNote)
				ui.Box(c).FillWidth().Height(1).Background(pal.Divider)
				ui.Row(c.Key("models-submit-row")).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
					ui.Text(c, "主动提交本地视频").FontSize(13.5).FontWeight(600).TextColor(pal.TextPrimary).SingleLine()
					ui.Spacer(c)
					renderSegmentedChoices(c, pal, "submit-q", []segChoice{
						{id: "quality", label: "精细 3D"},
						{id: "fast", label: "快速 3D"},
					}, submitQuality, func(id string) {
						a.mu.Lock()
						a.submitQuality = id
						a.mu.Unlock()
						a.invalidate()
					})
					a.renderJobMode(c, mode)
					if pillButton(c, "spatial-add-job", pal, iconPlus, "提交视频", true, !online || !managed || health.ConversionError != "") {
						a.SubmitLocalVideoJob()
					}
				})
				submitHint := "全片离线缓存（独立于实时档位）：高端卡精细 3D 最高每眼 1440P（5120×1440）· 码率自适应且保留 60fps；中端卡 1080P 精细 3D"
				if mode != spatial.Full && mode != spatial.Priority {
					submitHint = "预热/自动走实时策略（最高每眼 1080P · 28 Mbps）；选「完整/优先转换」启用离线高画质"
				}
				if !online {
					submitHint = "启动服务后可全片离线转 3D：高端卡精细 3D 最高每眼 1440P（5120×1440）· 码率自适应且保留 60fps"
				}
				if pico {
					submitHint = "PICO 离线缓存 · 高端显卡最高每眼 3840×2160，HEVC 全宽左右格式，码率自适应"
					if mode != spatial.Full && mode != spatial.Priority {
						submitHint = "PICO 实时缓存 · 测速后选择能跟上片源的最高档位，显卡性能不足时建议改为完整转换"
					}
				}
				if online && !managed {
					submitHint = "当前为外部 3D 服务，仅桌面托管模式支持提交视频"
				} else if health.ConversionError != "" {
					submitHint = health.ConversionError
				}
				ui.Text(c, submitHint).FontSize(11.5).TextColor(pal.TextMuted).SingleLine().Tooltip(submitHint)
			})

			if firstRun {
				surfaceCard(c.Key("storage-onboarding"), pal, 12, 12, 18).FillWidth().Gap(6).Children(func() {
					a.renderStorage(c, pal, true)
				})
			}
			renderToolChecks(c, pal, tools)
			// Section 1: Video 3D Model
			ui.Row(c.Key("video-models-head")).FillWidth().AlignItems(ui.Center).Padding(4, 2, 0, 2).Gap(8).Children(func() {
				ui.Text(c, "视频 3D 模型").FontSize(14).FontWeight(600).TextColor(pal.TextPrimary)
				ui.Spacer(c)
				ui.Text(c, "电脑端实时视频 3D 与全片缓存共用核心模型").FontSize(12).TextColor(pal.TextMuted).SingleLine()
			})
			for _, m := range models {
				if m.ID == spatial.ModelCore3D {
					a.renderModelCard(c, pal, m)
				}
			}

			// Section 2: Photo 3D Model
			ui.Row(c.Key("photo-picker")).FillWidth().AlignItems(ui.Center).Padding(8, 2, 0, 2).Gap(10).Children(func() {
				ui.Text(c, "图片 3D 模型").FontSize(14).FontWeight(600).TextColor(pal.TextPrimary)
				renderSegmentedChoices(c, pal, "photo", []segChoice{
					{id: "v3", label: "精细 V3（推荐）"},
					{id: "v2", label: "标准 V2（轻量）"},
				}, photo, func(version string) {
					a.mu.Lock()
					a.settings.PhotoModel = version
					a.saveAsyncLocked()
					a.mu.Unlock()
					a.invalidate()
				})
				ui.Spacer(c)
				ui.Text(c, "按需下载：普通显卡可跑精细 V3（1.34 GB），盘紧/网慢选标准 V2（99 MB）").FontSize(11.5).TextColor(pal.TextMuted).SingleLine()
			})
			for _, m := range models {
				if v := m.ID.PhotoVersion(); v != "" && (v == photo || m.Downloading) {
					a.renderModelCard(c, pal, m)
				}
			}

			// Section 3: AI Subtitle Models
			ui.Row(c.Key("subtitle-models-head")).FillWidth().AlignItems(ui.Center).Padding(8, 2, 0, 2).Gap(8).Children(func() {
				ui.Text(c, "AI 字幕模型").FontSize(14).FontWeight(600).TextColor(pal.TextPrimary)
				ui.Spacer(c)
				ui.Text(c, "可选 · 电脑端本地语音转写字幕，与视频/图片 3D 模型独立").FontSize(12).TextColor(pal.TextMuted).SingleLine()
			})
			for _, m := range models {
				if m.ID == spatial.ModelWhisperTurbo || m.ID == spatial.ModelWhisperDistil {
					a.renderModelCard(c, pal, m)
				}
			}

			// Maintenance row: standalone yt-dlp updater for Bilibili PC 3D fallback
			surfaceCard(c.Key("models-maintenance"), pal, 12, 12, 18).FillWidth().Children(func() {
				ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
					ui.Column(c).Grow(1).Gap(2).Children(func() {
						ui.Text(c, "取流组件维护").FontSize(13).FontWeight(600).TextColor(pal.TextPrimary)
						ytHint := "仅当 PC 3D 转换 B 站视频取流异常时尝试更新（yt-dlp），无需重启 3D 服务"
						if hasActiveJobs {
							ytHint = "当前有活跃转换任务，请待任务结束后再更新（yt-dlp）"
						} else if online && !managed {
							ytHint = "当前为外部 3D 服务，仅桌面托管模式支持一键更新 yt-dlp"
						} else if ytdlpStatus != "" {
							ytHint = ytdlpStatus
						}
						ui.Text(c, ytHint).FontSize(11.5).TextColor(pal.TextMuted).SingleLine().Tooltip(ytHint)
					})
					ytLbl := "更新取流组件"
					if ytdlpBusy {
						ytLbl = "正在更新…"
					}
					ytDisabled := ytdlpBusy || hasActiveJobs || spatialRtActive || (online && !managed)
					if pillButton(c, "update-ytdlp", pal, iconRefresh, ytLbl, false, ytDisabled) {
						a.UpgradeYtDlp()
					}
				})
			})

			// Collapsible minimal logs drawer
			ui.Row(c).FillWidth().Padding(4, 2, 0, 2).AlignItems(ui.Center).Children(func() {
				logToggle := ui.ButtonBase(c.Key("toggle-spatial-logs")).Gap(6).AlignItems(ui.Center).Cursor(ui.CursorPointer)
				lbl := "展开引擎与下载日志"
				if showLogs {
					lbl = "收起日志"
				}
				logToggle.Children(func() {
					ui.Text(c, lbl).FontSize(12).TextColor(pal.TextMuted)
				})
				if logToggle.Clicked() {
					a.mu.Lock()
					a.showSpatialLogs = !a.showSpatialLogs
					a.mu.Unlock()
					a.invalidate()
				}
				ui.Spacer(c)
				if iconGhostButton(c, "models-rescan", pal, iconRefresh, "重新扫描本地权重", pal.Accent, false) {
					go a.spatialManager.RefreshModels()
				}
			})

			if showLogs {
				renderLogBox(c, "spatial-log-box", pal, a.spatialManager.Logs())
			}
		})
	})
}

func (a *App) renderModelCard(c *ui.Context, pal Palette, m spatial.ModelInfo) {
	ringColor := pal.StatusIdle
	if m.Downloading {
		ringColor = pal.Accent
	} else if m.Installed {
		ringColor = pal.StatusOK
	} else if m.Error != "" {
		ringColor = pal.StatusErr
	}

	surfaceCard(c.Key("model-"+string(m.ID)), pal, 12, 14, 18).FillWidth().Gap(10).Children(func() {
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(14).Children(func() {
			drawProgressRing(c, "mring-"+string(m.ID), pal, 46, 3.5, float32(m.Progress), ringColor, m.Downloading, func() {
				if m.Downloading {
					ui.Text(c, fmt.Sprintf("%.0f%%", m.Progress*100)).FontSize(10).FontWeight(600).TextColor(pal.TextPrimary)
				} else {
					ui.Icon(c, iconModel).Size(17, 17).TextColor(ringColor)
				}
			})

			ui.Column(c).Grow(1).Gap(3).Children(func() {
				ui.Row(c).AlignItems(ui.Center).Gap(8).Children(func() {
					ui.Text(c, m.Name).FontSize(14).FontWeight(600).TextColor(pal.TextPrimary).SingleLine()
					ui.Box(c).Padding(1, 7).Radius(6).Background(pal.SubtleBg).Border(1, pal.CardBorder).Children(func() {
						ui.Text(c, m.Tag).FontSize(11).TextColor(pal.TextSecondary)
					})
				})
				meta := m.Description
				if m.Error != "" {
					meta = m.Error
				} else if m.Downloading {
					meta = m.StatusText
					if m.Speed != "" {
						meta += " · " + m.Speed
					}
				} else if m.Installed && m.SizeBytes > 0 {
					meta = "已就绪 · " + humanBytes(m.SizeBytes)
				} else if !m.Installed && !m.Downloading {
					switch m.ID {
					case spatial.ModelCore3D:
						meta = "用于视频转 3D · 下载视频模型和立体合成组件"
					case spatial.ModelPhotoV2, spatial.ModelPhotoV3:
						meta = "未下载 · " + m.Description
					default:
						meta = "未安装或模型为空 · " + m.Description
					}
				}
				metaColor := pal.TextSecondary
				if m.Error != "" {
					metaColor = pal.StatusErr
				}
				ui.Text(c, meta).FontSize(12).TextColor(metaColor).SingleLine().Tooltip(meta)
			})

			if m.Downloading {
				if pillButton(c, "cancel-"+string(m.ID), pal, iconStop, "取消", false, false) {
					a.spatialManager.CancelModelDownload(m.ID)
				}
			} else {
				btnLbl := "云端下载"
				accent := true
				if m.Installed {
					btnLbl = "校验重拉"
					accent = false
				}
				if pillButton(c, "dl-"+string(m.ID), pal, iconApk, btnLbl, accent, false) {
					a.DownloadCloudModel(m.ID)
				}
			}
		})

		if m.Downloading {
			drawDualLinearBar(c, "mbar-"+string(m.ID), pal, 0, float32(m.Progress), true, 3.5, pal.Accent)
		}
	})
}

var gpuProfileOptions = [...]struct{ id, label string }{
	{"auto", "自动"}, {"ultra", "精细"}, {"balanced", "均衡"}, {"lite", "轻量"},
}

// gpuTierLabel maps the service's profile label ("Tier 2 · Balanced") to the
// names shown on the choice pills.
func gpuTierLabel(label string) string {
	lower := strings.ToLower(label)
	for _, o := range gpuProfileOptions[1:] {
		if strings.Contains(lower, o.id) {
			return o.label
		}
	}
	return label
}

func (a *App) renderGpuProfilePills(c *ui.Context, pal Palette, profile string) {
	items := make([]segChoice, len(gpuProfileOptions))
	for i, o := range gpuProfileOptions {
		items[i] = segChoice{id: o.id, label: o.label}
	}
	renderSegmentedChoices(c, pal, "gpu", items, profile, func(id string) {
		a.setGpuProfile(id)
	})
}

func (a *App) renderGpuProfileRow(c *ui.Context, pal Palette, health spatial.HealthResponse, profile string, pending bool) {
	ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
		ui.Text(c, "实时 3D 效果").Width(86).FontSize(12.5).TextColor(pal.TextSecondary)
		a.renderGpuProfilePills(c, pal, profile)
		ui.Spacer(c)
		hint := "正在识别显卡…"
		col := pal.TextSecondary
		if health.GPUProfile != "" {
			hint = "当前 " + gpuTierLabel(health.GPUProfile)
			if gpu := shortGPU(health.GPU); gpu != "" {
				hint = "当前 " + gpu + " · " + gpuTierLabel(health.GPUProfile)
			}
		}
		if pending {
			hint, col = "重启 3D 转换后生效", pal.StatusWarn
		}
		ui.Text(c, hint).FontSize(12).TextColor(col).SingleLine().Tooltip(hint)
	})
}

// setGpuProfile is read by the service at launch, so a running service
// keeps its profile until the next restart.
func (a *App) setGpuProfile(id string) {
	a.mu.Lock()
	a.settings.GpuProfile = config.NormalizeGpuProfile(id)
	cfg := a.settings
	running := a.spatialManager.Ownership() != service.None || a.spatialOnline
	a.gpuProfilePending = running
	a.saveAsyncLocked()
	a.mu.Unlock()
	a.spatialManager.Configure(cfg)
	if running {
		a.setNotice("info", "已调整实时 3D 效果档位，重启 3D 转换后生效")
	}
	a.invalidate()
}
func renderLogBox(c *ui.Context, key string, pal Palette, lines []string) {
	surfaceCard(c.Key(key), pal, 14, 10, 12).FillWidth().Height(140).Children(func() {
		if len(lines) == 0 {
			ui.Text(c, "暂无输出").FontSize(11).TextColor(pal.TextMuted)
			return
		}
		ui.List(c.Key(key+"-scroll"), nil, len(lines)).Grow(1).FillWidth().Scrollbars(false).
			Rows(func(r ui.ListRow) {
				ui.Text(r.Context, lines[r.Index]).FontSize(11).MarginY(1.5).TextColor(pal.TextSecondary).SingleLine()
			})
	})
}
