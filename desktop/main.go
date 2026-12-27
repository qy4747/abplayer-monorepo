package main

import (
	"fmt"
	"os"
	"path/filepath"

	"github.com/egoist/mygo"
	"github.com/egoist/mygo/ui"

	"ab-player-desktop/internal/adb"
	"ab-player-desktop/internal/bootstrap"
	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/embedded"
	"ab-player-desktop/internal/sysproxy"
	"ab-player-desktop/uiapp"
)

// Set by build_desktop.ps1 -PicoTest. Keep the test package away from live
// libraries, pairing receipts, credentials and both production service ports.
var picoTestBuild string

func configureTestEnvironment() error {
	if picoTestBuild != "1" {
		return nil
	}
	config.DefaultOutputProfile = "pico_space_pro"
	mygo.App.SetName("ABPlayer Desktop PICO Test")
	root, err := os.UserCacheDir()
	if err != nil {
		return err
	}
	// A shell used for development or a previous release can have a live
	// ABPLAYER_DATA_DIR. The test binary must never inherit it.
	if err := os.Setenv("ABPLAYER_DATA_DIR", filepath.Join(root, "ABPlayer-PICO-Test")); err != nil {
		return err
	}
	if err := os.Setenv("AVM_PORT", "18770"); err != nil {
		return err
	}
	return os.Setenv("SPATIAL_PORT", "18790")
}

// mygo dialogs require a running event loop, including startup recovery.
func prepareRuntime(cfg *config.Settings, ask func(mygo.MessageOptions) (mygo.MessageResult, error)) bool {
	for {
		err := config.ActivateRuntime(*cfg)
		if err == nil {
			err = bootstrap.InstallMediaTools()
		}
		if err == nil {
			break
		}
		if cfg.RuntimeHome == "" {
			mygo.Dialog.Error("FFmpeg 解压失败", err.Error())
			return false
		}
		result, dialogErr := ask(mygo.MessageOptions{
			Type: mygo.MessageWarning, Title: "运行环境不可用", Message: cfg.RuntimeHome,
			Detail:  err.Error() + "\n可退出并检查磁盘。恢复默认会在 " + config.AppDataDir() + " 准备依赖，原文件保留。",
			Buttons: []string{"退出", "恢复默认并启动"}, DefaultButton: 0, CancelButton: 0,
		})
		if dialogErr != nil || result.Button != 1 {
			return false
		}
		cfg.RuntimeHome = ""
		if err := config.Save(*cfg); err != nil {
			mygo.Dialog.Error("恢复默认位置失败", err.Error())
			return false
		}
	}
	if err := adb.InstallBundled(); err != nil {
		mygo.Dialog.Error("随包 ADB 解压失败", "可在进入后点击「修复并检测 ADB」重新释放，或检查安全软件拦截：\n"+err.Error())
	}
	return true
}

func main() {
	if err := configureTestEnvironment(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	if len(os.Args) > 1 && os.Args[1] == "--verify-bundle" {
		if len(os.Args) != 2 {
			os.Exit(2)
		}
		if err := embedded.VerifyBundle(); err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		return
	}
	title, suffix := "ABPlayer Desktop", ""
	if config.IsPicoTest() {
		title, suffix = mygo.App.Name(), "-pico-test"
		if !mygo.App.RequestSingleInstanceLock() {
			return
		}
	}
	proxyErr := sysproxy.Apply()
	cfg, loadErr := config.LoadDesktop(embedded.HasServices())
	if !config.IsPicoTest() && !cfg.Staging() && !mygo.App.RequestSingleInstanceLock() {
		return
	}
	mygo.App.WhenReady(func() {
		if proxyErr != nil {
			mygo.Dialog.Error("系统代理初始化失败", proxyErr.Error())
			mygo.App.Quit()
			return
		}
		if loadErr != nil {
			mygo.Dialog.Error("无法读取桌面设置", loadErr.Error())
			mygo.App.Quit()
			return
		}
		if !prepareRuntime(&cfg, mygo.Dialog.Message) {
			mygo.App.Quit()
			return
		}
		app := uiapp.NewAppWithSettings(cfg)
		mygo.Theme.SetSource(mygo.ThemeLight)
		win := mygo.NewWindow(mygo.WindowOptions{
			Title:             title,
			Width:             960,
			Height:            650,
			MinWidth:          820,
			MinHeight:         540,
			TitleBarStyle:     mygo.TitleBarHidden,
			HideWindowButtons: true,
			StateKey:          "abplayer-desktop-main" + suffix,
			Content:           ui.View(app.View()),
		})
		_ = win.SetIcon(uiapp.DesktopWindowIconPNG)
		app.AttachWindow(win)

		showMainWindow := func() {
			if win.IsMinimized() {
				win.Restore()
			}
			win.Show()
			win.Focus()
		}

		mygo.App.OnSecondInstance(func(_ []string, _ string) {
			showMainWindow()
		})
		mygo.App.OnNotificationClick(func(_ string) {
			showMainWindow()
		})

		var (
			quitting     bool
			notifiedTray bool
			tray         *mygo.Tray
		)
		destroyTray := func() {
			if tray != nil {
				tray.Destroy()
				tray = nil
			}
			app.SetTrayActive(false)
		}
		requestQuit := func() {
			if quitting {
				return
			}
			quitting = true
			destroyTray()
			app.Shutdown()
			mygo.App.Quit()
		}
		app.SetQuitHandler(requestQuit)
		mygo.App.OnBeforeQuit(func(_ *mygo.QuitEvent) {
			quitting = true
			destroyTray()
			app.Shutdown()
		})

		if !app.IsStaging() {
			if t, err := mygo.NewTray(mygo.TrayOptions{
				ID:      "abplayer-desktop-tray" + suffix,
				Icon:    uiapp.DesktopWindowIconPNG,
				ToolTip: title,
			}); err == nil {
				tray = t
				app.SetTrayActive(true)
				tray.OnClick(func() {
					showMainWindow()
				})
				tray.OnRightClick(func() {
					snap := app.TraySnapshot()
					tray.SetToolTip(snap.ToolTip)
					items := []*mygo.MenuItem{
						{
							Label: "打开 ABPlayer 主界面",
							Click: func(*mygo.MenuItem, *mygo.Window) { showMainWindow() },
						},
						mygo.Separator(),
						{
							Label:    snap.AvmLine,
							Disabled: true,
						},
						{
							Label:    snap.SpatialLine,
							Disabled: true,
						},
					}
					if snap.QuestLine != "" {
						items = append(items, &mygo.MenuItem{
							Label:    snap.QuestLine,
							Disabled: true,
						})
					}
					items = append(items,
						mygo.Separator(),
						&mygo.MenuItem{
							Label: "完全退出（停止后台服务）",
							Click: func(*mygo.MenuItem, *mygo.Window) { requestQuit() },
						},
					)
					tray.SetMenu(mygo.NewMenu(items))
					tray.PopUpMenu()
					tray.SetMenu(nil)
				})
			}
		}

		win.OnClose(func(e *mygo.CloseEvent) {
			if !quitting && app.ShouldCloseToTray() {
				e.PreventDefault()
				win.Hide()
				snap := app.TraySnapshot()
				if tray != nil {
					tray.SetToolTip(snap.ToolTip)
				}
				if !notifiedTray {
					notifiedTray = true
					body := "服务仍在后台运行；左键托盘图标恢复窗口，右键可完全退出"
					if !snap.AvmRunning && !snap.SpatialRunning {
						body = "已隐藏至右下角系统托盘；左键恢复窗口，右键可完全退出"
					}
					_ = mygo.NewNotification(mygo.NotificationOptions{
						ID:     "abplayer-minimized-to-tray" + suffix,
						Title:  "ABPlayer 已最小化到托盘",
						Body:   body,
						Silent: true,
					}).Show()
				}
				return
			}
			destroyTray()
			app.Shutdown()
		})
	})
	if err := mygo.App.Run(); err != nil {
		fmt.Fprintln(os.Stderr, "ABPlayer Desktop 启动失败", err)
		os.Exit(1)
	}
}
