package uiapp

import (
	"fmt"
	"strings"

	"github.com/egoist/mygo/ui"
)

// USB device selection drives both APK installation and pairing.
func (a *App) renderSyncPage(c *ui.Context, pal Palette) {
	a.mu.Lock()
	a.invalidateChangedPairingLocked()
	dev := a.primaryDeviceLocked()
	questLabel := a.headsetStatusLocked()
	adbAvailable := a.adbAvailable
	toolsChecked := a.tools.checked
	adbAuthBusy := a.adbAuthBusy
	adbAuthStatus := a.adbAuthStatus
	adbRepairBusy := a.adbRepairBusy
	adbRepairStatus := a.adbRepairStatus
	hasUnauthOrOffline := false
	var devices []string
	selected := "请选择头显"
	for _, d := range a.devices {
		if d.IsWireless() {
			continue
		}
		if d.State == "unauthorized" || d.State == "offline" {
			hasUnauthOrOffline = true
		}
		if !d.OnlineHeadset() {
			continue
		}
		label := d.DisplayModel() + " · " + d.Serial
		devices = append(devices, label)
		if dev != nil && dev.Serial == d.Serial {
			selected = label
		}
	}
	apkBusy := a.apkBusy || a.scenes.busy
	staging := a.settings.Staging()
	ack := a.lastAck
	managed := a.spatialManager.ManagedRunning()
	bili := a.biliSession
	qrOpen := a.qrModalOpen
	qrLoading := a.qrLoading
	qrMat := a.qrMatrix
	qrStat := a.qrStatus
	pushBili := a.settings.PushBilibili
	pushAvm := a.settings.PushAvm
	avmEnabled := a.settings.AvmEnabled
	avmAgeConfirmed := a.avmAgeConfirmed || avmEnabled
	pushSpatial := a.settings.PushSpatial
	pending3D, ready3D := a.settings.SpatialSyncPending, a.sameLibraryLocked()
	avmOrigin := a.resolvedAvmOriginLocked()
	avmTok := a.resolvedAvmTokenLocked()
	spatialOrigin := a.resolvedSpatialOriginLocked()
	lanIP := a.activeLANIPLocked()
	manAvm := a.manualAvmURL
	manTok := a.manualAvmToken
	manSpatial := a.manualSpatial
	busy := a.pushBusy
	done := a.pushDone
	ws := a.wirelessStateLocked()
	wirelessReady := ws.ready
	pairedModel := a.pairedModelLocked()
	status := a.pushStatus
	a.mu.Unlock()

	questOn := dev != nil
	pairedDone := done || wirelessReady
	questShort := pairedModel
	if questOn && strings.TrimSpace(dev.DisplayModel()) != "" {
		questShort = dev.DisplayModel()
	}

	ui.Scroll(c.Key("sync-page-scroll")).Fill().Scrollbars(false).Children(func() {
		ui.Column(c.Key("page-sync")).FillWidth().Gap(14).Padding(0, 0, 20, 0).Children(func() {
			renderPageHeader(c, pal, "sync-head", "头显", "用数据线连接 Quest 或 PICO，安装应用并同步后即可拔线看片", nil)

			// Card 1: Headset Connection Card
			surfaceCard(c.Key("sync-device-card"), pal, 12, 14, 18).FillWidth().Gap(10).Children(func() {
				ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(14).Children(func() {
					hsSVG := svgHeadsetMuted
					if questOn || wirelessReady {
						hsSVG = svgHeadsetSolid
					}
					ui.Image(c, hsSVG).Size(48, 32)

					ui.Column(c).Grow(1).Gap(2).Children(func() {
						devTitle := "未检测到头显"
						devSub := "请通过数据线连接头显并保持亮屏解锁"
						subCol := pal.StatusWarn
						switch {
						case questOn:
							devTitle = questShort
							devSub = fmt.Sprintf("已识别 · 已授权 USB 调试 · %s", dev.Serial)
							subCol = pal.TextSecondary
						case len(devices) > 0:
							devTitle = "请选择头显"
							devSub = "在下方选择安装与同步使用的 USB 设备"
						case ws.live:
							devTitle = pairedModel + " · 局域网无线连接"
							if ws.active {
								devTitle = pairedModel + " · 局域网在线"
							}
							devSub = fmt.Sprintf("已通过令牌验证 · 头显 IP %s · 如需更新配置或装 APK 再插线即可", ws.peerIP)
							subCol = pal.TextSecondary
						case wirelessReady:
							devTitle = "已配对 · 局域网无线连接"
							if pairedModel != "" && pairedModel != "头显" {
								devTitle = pairedModel + " · 已配对 · 局域网无线连接"
							}
							devSub = "如需更新配置、重登 B 站或安装 APK，再插上数据线即可"
							subCol = pal.TextSecondary
						case !toolsChecked && !adbRepairBusy && adbRepairStatus == "":
							devTitle = "正在检测头显"
							devSub = "正在检测 ADB 与头显连接…"
							subCol = pal.TextMuted
						case !adbAvailable || adbRepairBusy || adbRepairStatus != "":
							devTitle = "ADB 服务异常"
							devSub = "ADB 不可用，无法通过数据线连接头显或安装 APK"
							if adbRepairStatus != "" {
								devSub = adbRepairStatus
							}
						case staging:
							devSub = "请通过数据线连接头显，并在头显内允许 USB 调试"
						case questLabel == "未授权":
							devTitle = "头显待授权"
							devSub = "请在头显内允许 USB 调试（不要先点文件传输）"
						}
						ui.Text(c, devTitle).FontSize(14.5).FontWeight(600).TextColor(pal.TextPrimary).SingleLine()
						ui.Text(c, devSub).FontSize(12).TextColor(subCol).SingleLine().Tooltip(devSub)
					})

					if questOn {
						ui.Row(c).AlignItems(ui.Center).Gap(6).Children(func() {
							statusDot(c, pal, true, false)
							ui.Text(c, "已连接").FontSize(13).FontWeight(600).TextColor(pal.StatusOK).SingleLine()
						})
					} else if wirelessReady {
						ui.Row(c).AlignItems(ui.Center).Gap(6).Children(func() {
							statusDot(c, pal, true, false)
							wLbl := "无线待命"
							if ws.active {
								wLbl = "Wi-Fi 在线"
							}
							ui.Text(c, wLbl).FontSize(13).FontWeight(600).TextColor(pal.StatusOK).SingleLine()
						})
					} else if toolsChecked && (!adbAvailable || adbRepairBusy || adbRepairStatus != "") {
						if pillButton(c, "sync-adb-repair", pal, iconRefresh, "修复并检测 ADB", false, adbRepairBusy) {
							a.RepairADB()
						}
					} else {
						ui.Row(c).AlignItems(ui.Center).Gap(6).Children(func() {
							statusDot(c, pal, false, !toolsChecked)
							lbl := "未连接"
							if !toolsChecked {
								lbl = "检测中"
							} else if questLabel == "未授权" {
								lbl = "待授权"
							}
							ui.Text(c, lbl).FontSize(12.5).FontWeight(500).TextColor(pal.TextMuted).SingleLine()
						})
					}
				})

				if len(devices) > 1 || (len(devices) > 0 && !questOn) {
					ui.Box(c).FillWidth().Height(1).Background(pal.Divider)
					ui.Row(c).FillWidth().Gap(10).AlignItems(ui.Center).Children(func() {
						ui.Text(c, "安装与同步设备").FontSize(12).TextColor(pal.TextSecondary)
						if apkBusy || busy {
							ui.Text(c, selected).FontSize(12.5).TextColor(pal.TextPrimary)
						} else if ui.Select(c.Key("target-quest"), &selected, devices).Grow(1).Changed() {
							if _, serial, ok := strings.Cut(selected, " · "); ok {
								a.mu.Lock()
								a.cancelPairingLocked()
								a.pushStatus = ""
								a.settings.TargetDeviceSerial = serial
								a.saveAsyncLocked()
								a.mu.Unlock()
								a.invalidate()
							}
						}
					})
				}
			})

			if !questOn && hasUnauthOrOffline {
				a.renderHeadsetAuthHelpCard(c, pal, "sync-hs-auth-help", adbAuthBusy, adbAuthStatus)
			}

			// Card 2: Headset APK install / update
			a.renderApkSection(c, pal)

			// Card 3: One-click sync action
			surfaceCard(c.Key("sync-action-card"), pal, 12, 14, 18).FillWidth().Gap(10).Children(func() {
				ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(14).Children(func() {
					ui.Column(c).Grow(1).Gap(3).Children(func() {
						ui.Text(c, "同步配置到头显").FontSize(14).FontWeight(600).TextColor(pal.TextPrimary)
						syncSub := "选择要覆盖写入头显的项目，未勾选项保留头显原有配置"
						syncCol := pal.TextSecondary
						if status != "" {
							syncSub = status
							if pairedDone {
								syncCol = pal.StatusOK
							} else if busy {
								syncCol = pal.Accent
							} else {
								syncCol = pal.StatusWarn
							}
						} else if ws.live {
							syncSub = fmt.Sprintf("已检测到头显在局域网在线（%s）· 无需保持插线", ws.peerIP)
							syncCol = pal.StatusOK
						} else if wirelessReady {
							syncSub = fmt.Sprintf("已配对（%s）· 当前通过局域网无线连接", pairedModel)
							syncCol = pal.StatusOK
						}
						ui.Text(c, syncSub).FontSize(12).TextColor(syncCol).SingleLine().Tooltip(syncSub)
					})
					if ack.Status == "partial" {
						for _, item := range []struct {
							id, label string
							failed    bool
						}{
							{"avm", "重试电脑连接", ack.Results.Avm.Failed()},
							{"spatial", "重试 PC 3D 转换", ack.Results.Spatial.Failed()},
							{"bilibili", "重试 B 站", ack.Results.Bilibili.Failed()},
							{"external", "重试第三方源", ack.Results.ExternalFailed()},
							{"cloud_drive", "重试网盘", ack.Results.CloudDriveFailed()},
							{"emby", "重试 Emby", ack.Results.EmbyFailed()},
						} {
							if item.failed && pillButton(c, "retry-"+item.id, pal, iconRefresh, item.label, false, apkBusy || busy) {
								a.retryPairing(item.id)
							}
						}
					}
					pushLbl := "同步到头显"
					if busy {
						pushLbl = "取消同步"
					} else if wirelessReady {
						pushLbl = "插线可更新配置"
					} else if !questOn {
						pushLbl = "请连接数据线"
					}
					if sizedPillButton(c, "sync-push-btn", pal, iconSync, pushLbl, !wirelessReady, apkBusy || (!questOn && !busy), 36, 16, 13) {
						if busy {
							a.stopPairing()
						} else if staging {
							a.PushConfigToQuest()
						} else {
							a.openSyncPicker()
						}
					}
				})

				if pending3D {
					ui.Box(c).FillWidth().Height(1).Background(pal.Divider)
					ui.Row(c.Key("pending-3d")).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
						if ready3D {
							ui.Text(c, "仅发送电脑和 PC 3D 连接信息，不含 B 站账号").Grow(1).FontSize(12).TextColor(pal.TextSecondary).SingleLine()
							if pillButton(c, "pending-3d-send", pal, iconSync, "补同步 PC 3D", true, apkBusy || busy || !questOn) {
								a.beginPairing("pending-spatial")
							}
						} else {
							ui.Text(c, "PC 3D 转换待同步，请先启动服务或等待准备完成").Grow(1).FontSize(12).TextColor(pal.TextSecondary).SingleLine()
							if pillButton(c, "pending-3d-open", pal, iconModel, "查看 3D 转换", false, busy) {
								a.switchTab(TabSpatial)
							}
						}
						if pillButton(c, "pending-3d-cancel", pal, nil, "取消补同步", false, busy) {
							a.mu.Lock()
							a.settings.SpatialSyncPending, a.settings.PushSpatial = false, false
							a.saveAsyncLocked()
							a.mu.Unlock()
							a.invalidate()
						}
					})
				}
			})

			// Paired confirmation banner (soft green feedback once synced or live over LAN)
			if pairedDone {
				doneTitle := "配对完成"
				if lanIP != "" {
					doneTitle = "配对完成 · " + lanIP
				}
				doneSub := "现在可以拔掉数据线，用 Wi-Fi 无线看片"
				if ws.live {
					if lanIP != "" {
						doneTitle = fmt.Sprintf("局域网已连接 · %s ↔ %s", lanIP, ws.peerIP)
					} else {
						doneTitle = "局域网已连接 · " + ws.peerIP
					}
					doneSub = "已收到头显带令牌的局域网访问，直接无线浏览播放即可；需修改配置时再插线"
				} else if wirelessReady {
					doneSub = "已切换局域网无线连接，可在头显内直接浏览播放；需更新配置时再插线即可"
				}
				ui.Row(c.Key("sync-done-card")).
					FillWidth().
					AlignItems(ui.Center).
					Gap(14).
					Padding(13, 18).
					Radius(12).
					Background(pal.StatusOKBg).
					Border(1, pal.StatusOKBorder).
					Children(func() {
						ui.Image(c, svgCheckCircle).Size(24, 24)
						ui.Column(c).Grow(1).Gap(2).Children(func() {
							ui.Text(c, doneTitle).FontSize(14).FontWeight(600).TextColor(pal.TextPrimary).SingleLine()
							ui.Text(c, doneSub).FontSize(12).TextColor(pal.TextSecondary).SingleLine()
						})
					})
			}

			if !staging {
				a.renderScenes(c, pal)
			}

			// Card 4: Animated USB-C <-> Wi-Fi visual connection bridge
			renderUsbWifiLinkCard(c, pal, "sync-usb-wifi", questOn, busy, pairedDone, lanIP, ws.peerIP, questShort)

			if staging {
				ui.Text(c, "AVM 片匣    "+avmOrigin+"    PC 3D 转换    "+spatialOrigin).FontSize(12).TextColor(pal.TextSecondary)
				return
			}

			// Expanded sync payload configuration (all visible, clean visual hierarchy)
			ui.Row(c.Key("sync-payload-head")).FillWidth().AlignItems(ui.Center).Padding(6, 2, 0, 2).Gap(8).Children(func() {
				ui.Text(c, "同步内容与连接地址").FontSize(14).FontWeight(600).TextColor(pal.TextPrimary)
				ui.Spacer(c)
				ui.Text(c, "开启的项目会在同步时一并写入头显").FontSize(12).TextColor(pal.TextMuted).SingleLine()
			})

			// Bilibili DPAPI account card
			surfaceCard(c.Key("sync-bili-card"), pal, 12, 14, 18).FillWidth().Gap(10).Children(func() {
				ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(12).Children(func() {
					pb := pushBili
					if ui.Switch(c.Key("sw-bili"), &pb).Changed() {
						a.mu.Lock()
						a.settings.PushBilibili = pb
						a.mu.Unlock()
						a.saveSettings()
					}
					ui.Column(c).Grow(1).Gap(2).Children(func() {
						title := "B 站账号"
						sub := "未登录 · 扫码后可一键同步到头显"
						if bili.LoggedIn {
							title = "B 站 · " + bili.Username
							sub = fmt.Sprintf("UID %d · 已登录", bili.Mid)
						}
						ui.Text(c, title).FontSize(13.5).FontWeight(600).TextColor(pal.TextPrimary).SingleLine()
						ui.Text(c, sub).FontSize(12).TextColor(pal.TextSecondary).SingleLine()
					})
					if pillButton(c, "bili-qr-btn", pal, iconQR, "扫码登录", !bili.LoggedIn, false) {
						if qrOpen {
							a.stopQRLogin()
						} else {
							a.StartBiliQRLogin()
						}
					}
					if iconGhostButton(c, "bili-import-btn", pal, iconFolder, "导入 cookies.txt", pal.Accent, false) {
						a.ImportCookiesFile()
					}
					if bili.LoggedIn && pillButton(c, "bili-pc-sync", pal, iconSync, "同步至 PC 3D 转换", false, !managed) {
						a.SyncBiliToSpatial()
					}
					if bili.LoggedIn || managed {
						if iconGhostButton(c, "bili-clear-btn", pal, iconTrash, "清除本机及托管 PC 3D 的 B 站凭据", pal.StatusErr, false) {
							a.ClearBiliSession()
						}
					}
				})

				if qrOpen {
					ui.Row(c.Key("bili-qr-box")).FillWidth().Padding(12, 14).Radius(10).Background(pal.PillBg).Border(1, pal.CardBorder).AlignItems(ui.Center).Gap(16).Children(func() {
						if qrMat != nil {
							drawQRMatrix(c, "bili-qr-canvas", qrMat, 128)
						} else {
							drawProgressRing(c, "bili-qr-wait", pal, 48, 3, 0, pal.Accent, qrLoading, nil)
						}
						ui.Column(c).Grow(1).Gap(6).Children(func() {
							ui.Text(c, "手机 B 站扫码").FontSize(13.5).FontWeight(600).TextColor(pal.TextPrimary)
							ui.Text(c, qrStat).FontSize(12).TextColor(pal.TextSecondary)
							ui.Row(c).Gap(8).Children(func() {
								if pillButton(c, "bili-qr-refresh", pal, iconRefresh, "刷新码", false, false) {
									a.StartBiliQRLogin()
								}
								if pillButton(c, "bili-qr-close", pal, iconClose, "收起", false, false) {
									a.stopQRLogin()
								}
							})
						})
					})
				}
			})

			// AVM + Spatial 3D LAN endpoints side-by-side (expanded, crisp 2-column row)
			ui.Row(c.Key("sync-endpoints-row")).FillWidth().AlignItems(ui.Stretch).Gap(12).Children(func() {
				surfaceCard(c.Key("sync-avm-card"), pal, 12, 14, 16).Grow(1).Gap(10).Children(func() {
					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
						pa := pushAvm
						if ui.Switch(c.Key("sw-avm"), &pa).Changed() {
							a.mu.Lock()
							a.settings.PushAvm = pa
							a.mu.Unlock()
							a.saveSettings()
						}
						ui.Text(c, "电脑连接地址与令牌").FontSize(13.5).FontWeight(600).TextColor(pal.TextPrimary)
					})
					u := manAvm
					if ui.TextInput(c.Key("sync-avm-url"), &u).FillWidth().Placeholder(avmOrigin).Changed() {
						a.mu.Lock()
						a.manualAvmURL = u
						a.manualAvmToken = ""
						a.manualTokenOrigin = ""
						manTok = ""
						a.mu.Unlock()
					}
					tk := manTok
					tokPh := "自动读取电脑连接令牌"
					if avmTok != "" {
						tokPh = "已自动获取（留空沿用）"
					}
					if ui.TextInput(c.Key("sync-avm-tok"), &tk).Password().FillWidth().Placeholder(tokPh).Changed() {
						a.mu.Lock()
						a.manualAvmToken = tk
						a.manualTokenOrigin = a.resolvedAvmOriginLocked()
						a.mu.Unlock()
					}
					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
						ae := avmEnabled
						swDisabled := !pushAvm || (!avmEnabled && !avmAgeConfirmed)
						if ui.Switch(c.Key("sw-avm-enabled"), &ae).Label("头显显示 AVM 片匣").Disabled(swDisabled).Changed() {
							a.mu.Lock()
							if ae && !a.avmAgeConfirmed && !a.settings.AvmEnabled {
								a.mu.Unlock()
								return
							}
							a.settings.AvmEnabled = ae
							if ae {
								a.avmAgeConfirmed = true
								if a.settings.LibraryDisabled {
									a.settings.LibraryDisabled = false
								}
							}
							a.mu.Unlock()
							a.saveSettings()
						}
						hint := "在头显显示 AVM 片匣（R18 成人影片管理，与 PC 文件夹共用令牌）"
						if !avmEnabled && !avmAgeConfirmed {
							hint = "首次开启 AVM 片匣（R18）请前往「AVM 片匣」页勾选满 18 周岁确认"
						}
						ui.Text(c, hint).FontSize(11.5).TextColor(pal.TextMuted).SingleLine().Tooltip(hint)
					})
				})

				surfaceCard(c.Key("sync-spatial-card"), pal, 12, 14, 16).Grow(1).Gap(10).Children(func() {
					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
						ps := pushSpatial
						if ui.Switch(c.Key("sw-spatial"), &ps).Changed() {
							a.mu.Lock()
							a.settings.PushSpatial = ps
							if !ps {
								a.settings.SpatialSyncPending = false
							}
							a.mu.Unlock()
							a.saveSettings()
						}
						ui.Text(c, "PC 3D 转换地址").FontSize(13.5).FontWeight(600).TextColor(pal.TextPrimary)
					})
					su := manSpatial
					if ui.TextInput(c.Key("sync-spatial-url"), &su).FillWidth().Placeholder(spatialOrigin).Changed() {
						a.mu.Lock()
						a.manualSpatial = su
						a.mu.Unlock()
					}
					ui.Text(c, "局域网地址自动识别，也可手动覆盖").FontSize(11.5).TextColor(pal.TextMuted).SingleLine()
				})
			})

		})
	})
}
