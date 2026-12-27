package uiapp

import (
	"context"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"sync"

	"ab-player-desktop/internal/adb"

	"github.com/egoist/mygo"
	"github.com/egoist/mygo/ui"
)

type scenePanel struct {
	target          adb.Device
	busy, expanded  bool
	showHidden      bool
	confirm, status string
	statusErr       bool
	items           []adb.Scene
}

func (a *App) headsetBusyLocked() bool {
	return a.apkBusy || a.pushBusy || a.extPluginBusy || a.scenes.busy
}

func sameSceneTarget(d *adb.Device, expected adb.Device) bool {
	return d != nil && d.OnlineHeadset() && d.Installed && d.Serial == expected.Serial &&
		d.AppCode == expected.AppCode && d.AppVer == expected.AppVer
}

func (a *App) pickScenes(target adb.Device) {
	a.mu.Lock()
	win := a.win
	lastDir := a.lastSceneDir
	a.mu.Unlock()
	go func() {
		// Prefer the last chosen folder when it still exists; otherwise fall back to bundled ScenePacks.
		var initial string
		if lastDir != "" {
			if info, err := os.Stat(lastDir); err == nil && info.IsDir() {
				initial = lastDir
			}
		}
		if initial == "" {
			if exe, err := os.Executable(); err == nil {
				packsRoot := filepath.Join(filepath.Dir(exe), "ScenePacks")
				if filepath.IsLocal(target.AppVer) && filepath.Base(target.AppVer) == target.AppVer {
					folder := filepath.Join(packsRoot, target.AppVer)
					if info, err := os.Stat(folder); err == nil && info.IsDir() {
						initial = folder
					}
				}
				if initial == "" {
					if info, err := os.Stat(packsRoot); err == nil && info.IsDir() {
						initial = packsRoot
					}
				}
			}
		}
		paths, err := a.openDialog(mygo.OpenDialogOptions{
			Parent:      win,
			Title:       "导入场景包到 " + target.DisplayModel() + "（可多选）",
			DefaultPath: initial,
			Multiple:    true,
			Filters:     []mygo.FileFilter{{Name: "ABPlayer 场景包", Extensions: []string{"abscene"}}},
		})
		if err != nil {
			a.setNotice("err", "选择场景包失败："+err.Error())
			return
		}
		if len(paths) == 0 {
			return
		}
		if dir := filepath.Dir(paths[0]); dir != "" && dir != "." {
			a.mu.Lock()
			a.lastSceneDir = dir
			a.mu.Unlock()
		}
		a.updateScenes(target, adb.SceneChange{Action: adb.ImportScene, Files: paths})
	}()
}

func (a *App) updateScenes(target adb.Device, change adb.SceneChange) {
	a.mu.Lock()
	if a.settings.Staging() || a.headsetBusyLocked() || !sameSceneTarget(a.primaryDeviceLocked(), target) {
		a.mu.Unlock()
		a.setNotice("warn", "头显已变化或正在执行其他操作，请重新选择")
		return
	}
	client := a.adbClient
	message := "正在读取头显场景…"
	if change.Action == adb.ImportScene {
		if len(change.Files) > 1 {
			message = fmt.Sprintf("正在校验 %d 个场景包，请保持 USB 连接", len(change.Files))
		} else if change.Expected.Title != "" {
			if change.Expected.Installed {
				message = "正在校验并替换「" + change.Expected.Title + "」，请保持 USB 连接"
			} else {
				message = "正在校验并传输「" + change.Expected.Title + "」，请保持 USB 连接"
			}
		} else {
			message = "正在校验并识别场景包，请保持 USB 连接"
		}
	}
	if change.Action == adb.RemoveScene || change.Action == adb.RestoreScene {
		message = "正在更新「" + change.Expected.Title + "」…"
	}
	a.scenes.target = target
	a.scenes.expanded = true
	a.scenes.busy = true
	a.scenes.confirm = ""
	a.scenes.status = message
	a.scenes.statusErr = false
	a.mu.Unlock()
	a.invalidate()

	var progMu sync.Mutex
	var importedNames, replacedNames []string
	if change.Action == adb.ImportScene && change.OnProgress == nil {
		change.OnProgress = func(done, total int, title string, replacing bool) {
			progMu.Lock()
			if replacing {
				replacedNames = append(replacedNames, title)
			} else {
				importedNames = append(importedNames, title)
			}
			progMu.Unlock()

			verb := "传输"
			if replacing {
				verb = "替换"
			}
			var msg string
			if total > 1 {
				msg = fmt.Sprintf("正在%s (%d/%d)「%s」，请保持 USB 连接", verb, done, total, title)
			} else {
				msg = fmt.Sprintf("正在校验并%s「%s」，请保持 USB 连接", verb, title)
			}
			a.mu.Lock()
			if a.scenes.busy && sameSceneTarget(a.primaryDeviceLocked(), target) && a.adbClient == client {
				a.scenes.status = msg
				a.scenes.statusErr = false
			}
			a.mu.Unlock()
			a.invalidate()
		}
	}

	go func() {
		var skipped []string
		if change.Action == adb.ImportScene && change.OnSkipBuiltin == nil {
			change.OnSkipBuiltin = func(title string) { skipped = append(skipped, title) }
		}
		items, err := client.ManageScenes(context.Background(), target, change)
		a.mu.Lock()
		a.scenes.busy = false
		a.scenes.status = ""
		a.scenes.statusErr = false
		if !sameSceneTarget(a.primaryDeviceLocked(), target) || a.adbClient != client {
			a.scenes = scenePanel{}
		} else if err != nil {
			a.scenes.status = err.Error()
			a.scenes.statusErr = true
			if items != nil {
				a.scenes.items = items
			}
		} else {
			a.scenes.items = items
			if countHiddenBuiltins(items) == 0 {
				a.scenes.showHidden = false
			}
			switch change.Action {
			case adb.ImportScene:
				progMu.Lock()
				imp, rep := append([]string(nil), importedNames...), append([]string(nil), replacedNames...)
				progMu.Unlock()
				a.scenes.status = formatImportResult(change, imp, rep)
				if len(skipped) > 0 {
					a.scenes.status += "，已跳过内置场景「" + strings.Join(skipped, "」、「") + "」"
				}
			case adb.RestoreScene:
				a.scenes.status = "已恢复「" + change.Expected.Title + "」"
			case adb.RemoveScene:
				if change.Expected.External {
					a.scenes.status = "已删除「" + change.Expected.Title + "」"
				} else {
					a.scenes.status = "已隐藏「" + change.Expected.Title + "」，删除 0 字节的 .hidden 标记会恢复显示"
				}
			}
		}
		a.mu.Unlock()
		a.invalidate()
	}()
}

func formatImportResult(change adb.SceneChange, imported, replaced []string) string {
	var msg string
	switch {
	case len(imported) == 1 && len(replaced) == 0:
		msg = "已导入「" + imported[0] + "」"
	case len(imported) == 0 && len(replaced) == 1:
		msg = "已替换「" + replaced[0] + "」"
	case len(imported) > 0 && len(replaced) == 0:
		msg = fmt.Sprintf("已导入 %d 个场景包", len(imported))
	case len(imported) == 0 && len(replaced) > 0:
		msg = fmt.Sprintf("已替换 %d 个场景包", len(replaced))
	case len(imported) > 0 && len(replaced) > 0:
		msg = fmt.Sprintf("已导入 %d 个、替换 %d 个场景包", len(imported), len(replaced))
	case change.Expected.Title != "":
		verb := "已导入"
		if change.Expected.Installed {
			verb = "已替换"
		}
		msg = verb + "「" + change.Expected.Title + "」"
	default:
		msg = "场景包导入完成"
	}
	return msg
}

func splitSceneGroups(items []adb.Scene) (present []adb.Scene, hiddenBuiltins []adb.Scene, externalCount int) {
	var damaged, externals, builtins []adb.Scene
	for _, item := range items {
		switch {
		case item.Damaged:
			damaged = append(damaged, item)
		case item.External && item.Installed:
			externals = append(externals, item)
			externalCount++
		case !item.External && item.Installed:
			builtins = append(builtins, item)
		case !item.External && !item.Installed:
			hiddenBuiltins = append(hiddenBuiltins, item)
		}
	}
	present = make([]adb.Scene, 0, len(damaged)+len(externals)+len(builtins))
	present = append(present, damaged...)
	present = append(present, externals...)
	present = append(present, builtins...)
	return present, hiddenBuiltins, externalCount
}

func countHiddenBuiltins(items []adb.Scene) int {
	n := 0
	for _, item := range items {
		if !item.External && !item.Installed {
			n++
		}
	}
	return n
}

func (a *App) renderScenes(c *ui.Context, pal Palette) {
	a.mu.Lock()
	dev := a.primaryDeviceLocked()
	if !a.scenes.busy && !sameSceneTarget(dev, a.scenes.target) {
		a.scenes = scenePanel{}
	}
	state, blocked := a.scenes, a.headsetBusyLocked()
	a.mu.Unlock()

	ready := dev != nil && dev.OnlineHeadset() && dev.Installed
	expanded := state.expanded && sameSceneTarget(dev, state.target)
	present, hiddenBuiltins, externalCount := splitSceneGroups(state.items)

	hint := "用 USB 连接 Quest 或 PICO，管理头显里的现有场景或导入场景包"
	hintColor := pal.TextSecondary
	switch {
	case dev != nil && !dev.Installed:
		hint = "安装新版 ABPlayer 并在头显上启动一次，即可读取场景"
	case ready && sameSceneTarget(dev, state.target) && state.status != "":
		hint = state.status
		if state.statusErr {
			hintColor = pal.StatusErr
		}
	case ready && expanded:
		if externalCount > 0 {
			hint = fmt.Sprintf("头显现有 %d 个场景（含 %d 个外置），支持多选 .abscene，场景 ID 相同会更新", len(present), externalCount)
		} else {
			hint = fmt.Sprintf("头显现有 %d 个场景；点「导入场景包」可一次导入一个或多个 .abscene", len(present))
		}
	case ready:
		hint = fmt.Sprintf("管理 %s 已有场景，或导入 .abscene 外置场景包", dev.DisplayModel())
	}

	surfaceCard(c.Key("scene-manager"), pal, 12, 14, 18).FillWidth().Gap(10).Children(func() {
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
			ui.Column(c).Grow(1).Gap(3).Children(func() {
				ui.Row(c).AlignItems(ui.Center).Gap(8).Children(func() {
					ui.Text(c, "场景管理").FontSize(14).FontWeight(600).TextColor(pal.TextPrimary)
					if expanded {
						countLabel := fmt.Sprintf("%d 个现有场景", len(present))
						ui.Box(c).Padding(1, 7).Radius(99).Background(pal.SubtleBg).Border(1, pal.CardBorder).Children(func() {
							ui.Text(c, countLabel).FontSize(11).FontWeight(500).TextColor(pal.TextSecondary).SingleLine()
						})
					}
				})
				ui.Text(c, hint).FontSize(12).TextColor(hintColor).SingleLine().Tooltip(hint)
			})
			if expanded {
				if pillButton(c, "scene-import", pal, iconPlus, "导入场景包", true, blocked) {
					a.pickScenes(*dev)
				}
				if iconGhostButton(c, "scene-refresh", pal, iconRefresh, "刷新场景", pal.Accent, false) && !blocked {
					a.updateScenes(*dev, adb.SceneChange{})
				}
				if pillButton(c, "scene-collapse", pal, iconCache, "收起", false, state.busy) {
					a.mu.Lock()
					a.scenes.expanded = false
					a.scenes.confirm = ""
					a.scenes.showHidden = false
					a.mu.Unlock()
					a.invalidate()
				}
			} else if pillButton(c, "scene-open", pal, iconCache, "管理场景", false, blocked || !ready) && ready {
				a.updateScenes(*dev, adb.SceneChange{})
			}
		})
		if !expanded {
			return
		}

		if len(present) == 0 {
			ui.Box(c).FillWidth().Padding(14, 12).Radius(10).Background(pal.PillBg).Border(1, pal.CardBorder).Center().Children(func() {
				emptyText := "头显中暂无可显示场景，可点击右上角「导入场景包」"
				if len(hiddenBuiltins) > 0 {
					emptyText = "当前没有可见场景，可导入场景包或在下方恢复已隐藏的内置场景"
				}
				ui.Text(c, emptyText).FontSize(12).TextColor(pal.TextMuted)
			})
		} else {
			const cols = 3
			for rowStart := 0; rowStart < len(present); rowStart += cols {
				rowEnd := min(rowStart+cols, len(present))
				ui.Row(c.Key(fmt.Sprintf("scene-row-%d", rowStart))).FillWidth().Gap(8).Children(func() {
					for i := rowStart; i < rowEnd; i++ {
						a.renderSceneTile(c.Key("scene-"+present[i].ID), pal, state, present[i], blocked)
					}
					for pad := rowEnd - rowStart; pad < cols; pad++ {
						ui.Box(c).Grow(1)
					}
				})
			}
		}

		if len(hiddenBuiltins) > 0 {
			ui.Box(c).FillWidth().Height(1).Background(pal.Divider)
			ui.Row(c.Key("scene-hidden-bar")).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
				ui.Text(c, fmt.Sprintf("已隐藏 %d 个内置场景", len(hiddenBuiltins))).Grow(1).FontSize(12).TextColor(pal.TextSecondary).SingleLine()
				toggleLabel := "查看已隐藏"
				if state.showHidden {
					toggleLabel = "收起已隐藏"
				}
				if sizedPillButton(c, "scene-hidden-toggle", pal, nil, toggleLabel, false, blocked, 26, 10, 11.5) {
					a.mu.Lock()
					a.scenes.showHidden = !a.scenes.showHidden
					a.mu.Unlock()
					a.invalidate()
				}
			})
			if state.showHidden {
				const cols = 3
				for rowStart := 0; rowStart < len(hiddenBuiltins); rowStart += cols {
					rowEnd := min(rowStart+cols, len(hiddenBuiltins))
					ui.Row(c.Key(fmt.Sprintf("scene-hidden-row-%d", rowStart))).FillWidth().Gap(8).Children(func() {
						for i := rowStart; i < rowEnd; i++ {
							item := hiddenBuiltins[i]
							ui.Row(c.Key("scene-hidden-"+item.ID)).Grow(1).AlignItems(ui.Center).Gap(8).
								Padding(8, 10).Radius(9).Background(pal.PillBg).Border(1, pal.CardBorder).Children(func() {
								ui.Text(c, item.Title).Grow(1).FontSize(12.5).FontWeight(500).TextColor(pal.TextSecondary).SingleLine().Tooltip(item.Title)
								if sizedPillButton(c, "restore", pal, iconRefresh, "恢复", false, blocked, 26, 10, 11.5) {
									a.updateScenes(state.target, adb.SceneChange{Action: adb.RestoreScene, Expected: item})
								}
							})
						}
						for pad := rowEnd - rowStart; pad < cols; pad++ {
							ui.Box(c).Grow(1)
						}
					})
				}
			}
		}
	})
}

func (a *App) renderSceneTile(c *ui.Context, pal Palette, state scenePanel, item adb.Scene, blocked bool) {
	bg, border := pal.PillBg, pal.CardBorder
	meta := "内置"
	metaColor := pal.TextMuted
	switch {
	case item.Damaged:
		bg, border = pal.StatusWarnBg, pal.StatusWarnBdr
		meta = "已损坏 · 请删除重导"
		metaColor = pal.StatusErr
	case item.Creator:
		meta = "创作者"
		if item.Bytes > 0 {
			meta = fmt.Sprintf("创作者 · %s", humanBytes(item.Bytes))
		}
		metaColor = pal.Accent
	case item.External:
		meta = "外置"
		if item.Bytes > 0 {
			meta = fmt.Sprintf("外置 · %s", humanBytes(item.Bytes))
		}
		metaColor = pal.Accent
	}

	action, icon, tint := "隐藏", iconMin, pal.TextSecondary
	if item.External {
		action, icon, tint = "删除", iconTrash, pal.StatusErr
	}
	confirm := state.confirm == item.ID
	toggleConfirm := func(id string) {
		a.mu.Lock()
		a.scenes.confirm = id
		a.mu.Unlock()
		a.invalidate()
	}

	ui.Column(c).Grow(1).Radius(10).Padding(10, 12).Gap(6).Background(bg).Border(1, border).Children(func() {
		if confirm {
			ui.Text(c, item.Title).FontSize(13).FontWeight(600).TextColor(pal.TextPrimary).SingleLine().Tooltip(item.Title)
			warn := "仅隐藏内置场景，可随时恢复"
			if item.External {
				warn = "删除头显包并释放空间"
			}
			ui.Text(c, warn).FontSize(11.5).TextColor(pal.TextSecondary).SingleLine()
			ui.Row(c).FillWidth().Gap(6).AlignItems(ui.Center).Children(func() {
				if sizedPillButton(c, "cancel", pal, nil, "取消", false, blocked, 26, 10, 11.5) {
					toggleConfirm("")
				}
				if sizedPillButton(c, "confirm", pal, icon, "确认"+action, true, blocked, 26, 10, 11.5) {
					a.updateScenes(state.target, adb.SceneChange{Action: adb.RemoveScene, Expected: item})
				}
			})
			return
		}
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(6).Children(func() {
			ui.Text(c, item.Title).Grow(1).FontSize(13).FontWeight(600).TextColor(pal.TextPrimary).SingleLine().Tooltip(item.Title)
			if iconGhostButton(c, "remove", pal, icon, action, tint, false) && !blocked {
				toggleConfirm(item.ID)
			}
		})
		ui.Text(c, meta).FontSize(11.5).TextColor(metaColor).SingleLine().Tooltip(meta)
	})
}
