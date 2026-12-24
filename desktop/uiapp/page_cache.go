package uiapp

import (
	"fmt"
	"strings"

	"github.com/egoist/mygo/ui"

	"ab-player-desktop/internal/spatial"
)

func jobModeLabel(mode spatial.JobMode) string {
	switch mode {
	case spatial.Full:
		return "完整转换"
	case spatial.Priority:
		return "优先转换"
	case spatial.Prewarm:
		return "仅预热"
	default:
		return "自动（长片预热）"
	}
}

func converting(it spatial.Item) bool {
	switch it.Metrics.Stage {
	case "prewarmed_idle", "ready_full", "error":
		return false
	case "prewarming", "rendering", "queued":
		return true
	}
	return it.Status == "buffering" || it.Status == "queued" || it.Status == "ready_partial"
}

// A queued job belongs in the conversion filter but has no active waveform.
func encoding(it spatial.Item) bool {
	return converting(it) && it.Metrics.Stage != "queued" && it.Status != "queued"
}

// The HTTP decoder transfers ownership of a fresh slice at publication.
// Build the subsets and summary once. A frame only looks up visible rows.
type queueSnapshot struct {
	items          []spatial.Item
	active, pinned []int
	liveFPS        float64
	animating      bool
}

func snapshotQueue(items []spatial.Item) queueSnapshot {
	q := queueSnapshot{items: items}
	for i, it := range items {
		if it.Retained {
			q.pinned = append(q.pinned, i)
		}
		if converting(it) {
			q.active = append(q.active, i)
		}
		if encoding(it) {
			q.animating = true
			q.liveFPS = max(q.liveFPS, it.Metrics.EncodeFPS)
		}
	}
	return q
}

func (q queueSnapshot) rows(filter int) (int, func(int) spatial.Item) {
	switch filter {
	case 1:
		return len(q.active), func(i int) spatial.Item { return q.items[q.active[i]] }
	case 2:
		return len(q.pinned), func(i int) spatial.Item { return q.items[q.pinned[i]] }
	default:
		return len(q.items), func(i int) spatial.Item { return q.items[i] }
	}
}

func (a *App) renderJobMode(c *ui.Context, mode spatial.JobMode) {
	modes := [...]spatial.JobMode{spatial.Full, spatial.Priority, spatial.Prewarm, spatial.Auto}
	labels := make([]string, len(modes))
	for i, m := range modes {
		labels[i] = jobModeLabel(m)
	}
	selected := jobModeLabel(mode)
	if ui.Select(c.Key("spatial-job-mode"), &selected, labels).Width(172).Tooltip("完整或优先转换会离线缓存全片，预热或自动模式使用实时转换设置").Changed() {
		for i, label := range labels {
			if label == selected {
				a.mu.Lock()
				a.jobMode = modes[i]
				a.mu.Unlock()
				a.invalidate()
				break
			}
		}
	}
}

func (a *App) renderCachePage(c *ui.Context, pal Palette) {
	a.mu.Lock()
	online := a.spatialOnline
	port := a.settings.SpatialPort
	health := a.spatialHealth
	queue := a.queue
	cache := a.spatialCache
	disk := a.diskCache
	fpsHist := a.fpsHistory
	filter := a.cacheFilter
	power := a.powerLocked(TabSpatial)
	a.mu.Unlock()

	managed := a.spatialManager.ManagedRunning()

	var usedPct float32
	if cache.LimitBytes > 0 {
		usedPct = float32(cache.UsedBytes) / float32(cache.LimitBytes)
	} else if cache.DiskConstrained {
		usedPct = 1.0
	}
	activeCount, pinnedCount, liveFPS := len(queue.active), len(queue.pinned), queue.liveFPS

	ui.Column(c.Key("page-cache")).Fill().Gap(14).Children(func() {
		renderPageHeader(c, pal, "cache-head", "缓存管理", "查看 3D 转换队列、实时编码速度与本地磁盘占用", func() {
			ui.Row(c).AlignItems(ui.Center).Gap(8).Children(func() {
				if !online && pillButton(c, "cache-start-spatial", pal, iconPower, power.button+" · PC 3D 转换", true, power.locked) {
					a.toggleService(TabSpatial, power)
				}
				if iconGhostButton(c, "cache-refresh", pal, iconRefresh, "刷新队列", pal.Accent, false) {
					go a.pollSpatialOnce()
				}
			})
		})

		// Top dual-card strip: Cache Quota Ring + Live Buffering Sparkline
		ui.Row(c.Key("cache-hero")).FillWidth().AlignItems(ui.Stretch).Gap(12).Children(func() {
			// Card 1: Cache Quota
			surfaceCard(c.Key("cache-quota-card"), pal, 12, 14, 18).Grow(1).Gap(10).Children(func() {
				ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(14).Children(func() {
					ringColor := pal.Accent
					if usedPct > 0.85 {
						ringColor = pal.StatusWarn
					}
					drawProgressRing(c, "cache-quota-ring", pal, 52, 4, usedPct, ringColor, queue.animating, func() {
						ui.Text(c, fmt.Sprintf("%.0f%%", clamp01(usedPct)*100)).FontSize(11).FontWeight(600).TextColor(pal.TextPrimary)
					})
					ui.Column(c).Grow(1).Gap(3).Children(func() {
						ui.Row(c).AlignItems(ui.Center).Gap(8).Children(func() {
							ui.Text(c, "缓存空间").FontSize(14).FontWeight(600).TextColor(pal.TextPrimary)
							statusDot(c, pal, online, activeCount > 0)
						})
						usedStr := humanBytes(cache.UsedBytes)
						limStr := humanBytes(cache.LimitBytes)
						usageLine := usedStr + " / " + limStr
						if cache.LimitBytes == 0 {
							if cache.DiskConstrained {
								if cache.DiskFreeBytes != nil {
									usageLine = fmt.Sprintf("磁盘空间不足（可用 %s）", humanBytes(*cache.DiskFreeBytes))
								} else {
									usageLine = "磁盘空间不足（请更换缓存位置或清理空间）"
								}
							} else {
								usedStr = humanBytes(disk.VideoCacheBytes)
								limStr = "10.00 GB"
								usageLine = usedStr + " / " + limStr
							}
						}
						ui.Text(c, usageLine).FontSize(12.5).TextColor(pal.TextSecondary).SingleLine()
						ui.Text(c, fmt.Sprintf("固定缓存 %d · 字幕 %s · 权重 %s", pinnedCount, humanBytes(disk.SubtitleCacheBytes), humanBytes(disk.ModelsTotalBytes))).
							FontSize(11.5).TextColor(pal.TextMuted).SingleLine()
					})
				})
				if online {
					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
						ui.Text(c, "空间不足时自动回收未固定缓存").Grow(1).SingleLine().FontSize(11.5).TextColor(pal.TextMuted)
						if sizedPillButton(c, "cache-clear-unretained", pal, iconTrash, "清理未固定", false, !managed, 28, 11, 12) {
							a.ClearUnretainedCache()
						}
					})
				}
			})

			// Card 2: Live Buffering Telemetry Sparkline
			surfaceCard(c.Key("cache-fps-card"), pal, 12, 14, 18).Width(286).Gap(6).Children(func() {
				ui.Row(c).FillWidth().AlignItems(ui.Center).Children(func() {
					ui.Text(c, "转换速度").FontSize(13).FontWeight(600).TextColor(pal.TextPrimary)
					ui.Spacer(c)
					metricLabel := "空闲"
					if !online {
						metricLabel = "离线"
					} else if liveFPS > 0 {
						metricLabel = fmt.Sprintf("%.1f FPS", liveFPS)
					} else if activeCount > 0 {
						metricLabel = fmt.Sprintf("%d 队列", activeCount)
					}
					ui.Text(c, metricLabel).FontSize(12).FontWeight(600).TextColor(pal.Accent).SingleLine()
				})
				drawSparkline(c, "cache-fps-spark", pal, fpsHist, 56, pal.Accent)
				ui.Spacer(c)
				gpuName := fmt.Sprintf("未连接 :%d", port)
				if online {
					gpuName = strings.TrimSpace(health.GPU)
					if health.ConversionError != "" {
						gpuName = health.ConversionError
					}
					if gpuName == "" {
						gpuName = "PC 3D 转换在线"
					}
				}
				ui.Text(c, gpuName).FontSize(11.5).TextColor(pal.TextMuted).SingleLine()
			})
		})

		// Filter strip with spring sliding pill
		ui.Row(c.Key("cache-filter-row")).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
			a.renderCacheFilterSeg(c, pal, filter, len(queue.items), activeCount, pinnedCount)
			ui.Spacer(c)
		})

		// Queue & Cache items list
		surfaceCard(c.Key("cache-list-card"), pal, 12, 10, 12).Grow(1).FillWidth().Children(func() {
			if !online {
				a.renderEmptyState(c, pal, iconCache, "PC 3D 转换未运行", fmt.Sprintf("启动本地 :%d 引擎后可查看转换进度和缓存", port))
				return
			}
			count, row := queue.rows(filter)
			if count == 0 {
				a.renderEmptyState(c, pal, iconCache, "暂无缓存队列", "在「3D 转换」页提交视频或在头显发起 3D 转换后，将在此显示转换进度与缓存")
				return
			}
			ui.List(c.Key("cache-scroll"), &a.queueLists[filter], count).
				Grow(1).FillWidth().Scrollbars(false).
				ItemKey(func(i int) any { return row(i).ID }).
				Rows(func(r ui.ListRow) { a.renderCacheItemRow(r.Context, pal, row(r.Index)) })
		})
	})
}

func (a *App) renderCacheFilterSeg(c *ui.Context, pal Palette, current, total, active, pinned int) {
	labels := []string{
		fmt.Sprintf("全部 %d", total),
		fmt.Sprintf("转换 %d", active),
		fmt.Sprintf("固定缓存 %d", pinned),
	}
	const segW = float32(82)
	const segGap = float32(3)
	track := ui.Row(c.Key("cache-seg")).Height(32).Padding(2).Gap(segGap).Radius(9).Background(pal.SubtleBg).Border(1, pal.CardBorder)
	x := track.AnimateTo("seg-x", float32(current)*(segW+segGap), springPill)
	track.Draw(func(p *ui.Painter, r ui.Rect) {
		pill := ui.Rect{X: r.X + 2 + x, Y: r.Y + 2, W: segW, H: r.H - 4}
		p.Shadow(pill, 7, 0, 1, 3, 0, pal.PillShadow)
		p.Fill(pill, pal.PillBg, 7)
		p.Stroke(pill, pal.DockPillEdge, 7, 1)
	})
	track.Children(func() {
		for i, lbl := range labels {
			idx := i
			btn := ui.ButtonBase(c.Key(fmt.Sprintf("seg-%d", i))).Width(segW).Height(28).Center().Cursor(ui.CursorPointer)
			col := pal.TextSecondary
			weight := 500
			if current == idx {
				col, weight = pal.Accent, 600
			}
			btn.Children(func() {
				ui.Text(c, lbl).FontSize(12).FontWeight(weight).SingleLine().TextColor(col)
			})
			if btn.Clicked() {
				a.mu.Lock()
				a.cacheFilter = idx
				a.mu.Unlock()
				a.invalidate()
			}
		}
	})
}

func (a *App) renderCacheItemRow(c *ui.Context, pal Palette, it spatial.Item) {
	m := it.Metrics
	isBusy := converting(it)
	badgeColor := pal.StatusIdle
	stageTag := m.Stage
	if stageTag == "" {
		stageTag = it.Status
	}
	switch stageTag {
	case "ready_full":
		badgeColor, stageTag = pal.StatusOK, "已完整转换"
	case "prewarming":
		badgeColor, stageTag = pal.Accent, "预热中"
	case "prewarmed_idle":
		badgeColor, stageTag = pal.StatusOK, "已预热 · 等待播放"
	case "rendering":
		badgeColor, stageTag = pal.Accent, "完整转换中"
		if it.Focused || it.Mode == spatial.Priority {
			stageTag = "优先转换中"
		}
	case "ready_partial":
		badgeColor, stageTag = pal.Accent, "边播边缓"
	case "buffering":
		badgeColor, stageTag = pal.Accent, "缓冲中"
	case "queued":
		badgeColor, stageTag = pal.StatusWarn, "排队中"
		if it.Mode != spatial.Auto {
			stageTag = jobModeLabel(it.Mode) + " · 排队中"
		}
	case "error":
		badgeColor, stageTag = pal.StatusErr, "失败"
	}

	row := ui.Column(c.Key("item-"+it.ID)).
		FillWidth().
		MarginY(4).
		Padding(12, 16).
		Gap(8).
		Radius(10).
		Background(pal.PillBg).
		Border(1, pal.CardBorder)

	hov := clamp01(row.AnimateTo("hov", boolFloat(row.Hovered()), hoverEase))
	row.Draw(func(p *ui.Painter, r ui.Rect) {
		if hov > 0.01 {
			p.Fill(r, pal.HoverFill.Alpha(0.05*hov), 10)
		}
	})

	row.Children(func() {
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
			// Status dot
			ui.Box(c).Size(7, 7).Draw(func(p *ui.Painter, r ui.Rect) {
				p.Fill(r, badgeColor, 3.5)
			})
			title := strings.TrimSpace(it.Title)
			if title == "" {
				title = it.ID
			}
			ui.Text(c, title).FontSize(13).FontWeight(600).Grow(1).SingleLine().TextColor(pal.TextPrimary).Tooltip(title)

			// Compact status pill
			ui.Box(c).Padding(2, 8).Radius(6).Background(badgeColor.Alpha(0.13)).Children(func() {
				ui.Text(c, stageTag).FontSize(11).FontWeight(500).SingleLine().TextColor(badgeColor)
			})

			// Minimal graphic action icons
			if isBusy || m.Stage == "prewarmed_idle" {
				if iconGhostButton(c, "focus-"+it.ID, pal, iconZap, "优先转换完整视频", pal.Accent, it.Focused) {
					a.FocusItem(it.ID)
				}
			}
			pinTip := "固定缓存（自动回收时保留）"
			if it.Retained {
				pinTip = "取消固定"
			}
			if iconGhostButton(c, "pin-"+it.ID, pal, iconPin, pinTip, pal.Accent, it.Retained) {
				a.ToggleRetainItem(it.ID, !it.Retained)
			}
			delIcon := iconTrash
			delTip := "移入回收站"
			if isBusy {
				delIcon = iconStop
				delTip = "取消当前转码"
			}
			if iconGhostButton(c, "del-"+it.ID, pal, delIcon, delTip, pal.StatusErr, false) {
				a.CancelOrDeleteItem(it)
			}
		})

		// Dual-layer linear progress track (download underlay + 3D buffer foreground)
		mainProg := float32(it.Progress)
		if it.Status == "ready_full" {
			mainProg = 1.0
		}
		dlProg := float32(it.DownloadProgress)
		if it.Source == "local" || dlProg <= 0 {
			dlProg = mainProg
		}
		drawDualLinearBar(c, "bar-"+it.ID, pal, dlProg, mainProg, encoding(it), 4, badgeColor)

		// Single crisp telemetry footer line
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
			bufText := fmt.Sprintf("%s / %s", formatDurationSec(it.BufferedSeconds), formatDurationSec(it.DurationSeconds))
			if it.Width > 0 && it.Height > 0 {
				prefix := fmt.Sprintf("%d×%d", it.Width, it.Height)
				switch it.RenderProfile {
				case "offline":
					prefix = "离线 " + prefix
				case "realtime":
					prefix = "实时 " + prefix
				}
				if it.OutputProfile == "pico_space_pro" {
					prefix = "PICO " + prefix
				}
				bufText = prefix + " · " + bufText
			} else if it.OutputProfile == "pico_space_pro" && it.RenderProfile == "realtime" && it.Status == "buffering" {
				bufText = "PICO 正在测算实时分辨率 · " + bufText
			}
			if it.Seekable {
				bufText += " · 可拖进度"
			}
			ui.Text(c, bufText).FontSize(11).TextColor(pal.TextMuted).SingleLine()
			ui.Spacer(c)
			var rightParts []string
			if m.EncodeFPS > 0 {
				rightParts = append(rightParts, fmt.Sprintf("%.1f FPS", m.EncodeFPS))
			}
			if m.RealtimeFactor > 0 {
				rightParts = append(rightParts, fmt.Sprintf("%.2fx", m.RealtimeFactor))
			}
			if m.DiskBytes > 0 {
				rightParts = append(rightParts, humanBytes(m.DiskBytes))
			}
			if len(rightParts) == 0 {
				rightParts = append(rightParts, fmt.Sprintf("%.0f%%", clamp01(mainProg)*100))
			}
			ui.Text(c, strings.Join(rightParts, " · ")).FontSize(11).TextColor(pal.TextSecondary).SingleLine()
		})
	})
}

func statusDot(c *ui.Context, pal Palette, online, active bool) {
	col := pal.StatusIdle
	if active {
		col = pal.Accent
	} else if online {
		col = pal.StatusOK
	}
	ui.Box(c).Size(7, 7).Draw(func(p *ui.Painter, r ui.Rect) {
		p.Fill(r, col, 3.5)
	})
}

func (a *App) renderEmptyState(c *ui.Context, pal Palette, icon *ui.SVG, title, sub string) {
	ui.Column(c).Fill().Center().Gap(8).Children(func() {
		ui.Box(c).Size(44, 44).Radius(14).Background(pal.SubtleBg).Border(1, pal.CardBorder).Center().Children(func() {
			ui.Icon(c, icon).Size(20, 20).TextColor(pal.TextMuted)
		})
		ui.Text(c, title).FontSize(13).FontWeight(500).TextColor(pal.TextSecondary)
		ui.Text(c, sub).FontSize(11.5).TextColor(pal.TextMuted)
	})
}
