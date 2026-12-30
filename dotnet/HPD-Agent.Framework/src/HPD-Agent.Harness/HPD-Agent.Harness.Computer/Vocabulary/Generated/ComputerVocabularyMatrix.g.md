# Generated computer harness capability matrix

Generated from the pinned vocabularies. A count is the number of native rules or route steps; `—` means the OS has none. `*` marks entries still marked `verify`.

## Roles

| Role | Kind | UIA | AT-SPI | AX |
|---|---|---|---|---|
| `button` | interactive | 1 | 4 | 8* |
| `checkbox` | interactive | 1 | 2 | 1 |
| `radio` | interactive | 1 | 1 | 1 |
| `switch` | interactive | 1* | 2 | 2 |
| `link` | interactive | 1 | 2 | 1* |
| `textbox` | interactive | 2 | 6 | 7* |
| `combobox` | interactive | 1 | 2 | 2 |
| `listbox` | interactive | 1 | 2 | 1* |
| `option` | interactive | 1 | 1 | 3* |
| `menuitem` | interactive | 1 | 4 | 2 |
| `menubutton` | interactive | 2 | 2 | 1 |
| `tab` | interactive | 1 | 1 | 2* |
| `treeitem` | interactive | 1 | 1 | 1 |
| `slider` | interactive | 1 | 2 | 2* |
| `spinbutton` | interactive | 1 | 1 | 1 |
| `cell` | interactive | 3 | 1 | 1 |
| `window` | surface | 1 | 3 | 2 |
| `dialog` | surface | 2 | 5 | 1 |
| `alertdialog` | surface | — | 1* | 1* |
| `sheet` | surface | — | — | 1 |
| `popover` | surface | — | — | 1 |
| `menu` | surface | 1 | 2 | 1 |
| `tooltip` | surface | 1 | 1 | 2* |
| `application` | container | — | 1 | 2 |
| `menubar` | container | 1 | 1 | 1 |
| `toolbar` | container | 2 | 1 | 1 |
| `tablist` | container | 1 | 1 | 1 |
| `tabpanel` | container | — | — | 1* |
| `radiogroup` | container | — | — | 1 |
| `list` | container | 1 | 2 | 2 |
| `listitem` | content | 1* | 1 | — |
| `table` | container | 1 | 1 | 1 |
| `grid` | container | 1 | 1* | 1 |
| `row` | container | 1 | 1 | 2 |
| `columnheader` | content | 1 | 2 | 1 |
| `rowheader` | content | — | 2 | — |
| `tree` | container | 1 | 2 | 2 |
| `scrollarea` | container | — | 2 | 1 |
| `scrollbar` | container | 1 | 1 | 1 |
| `splitter` | container | — | 1 | 1 |
| `separator` | content | 1 | 1 | 1 |
| `handle` | content | 1 | — | 2 |
| `document` | container | 2 | 7 | 1* |
| `webarea` | container | 2* | 1 | 1* |
| `group` | container | 6 | 23 | 11* |
| `text` | content | 1 | 9 | 1 |
| `heading` | content | 1* | 1 | 1* |
| `paragraph` | content | — | 1 | 1* |
| `image` | content | 1 | 7 | 2* |
| `progressbar` | content | 1 | 1 | 2 |
| `meter` | content | — | 2 | 3* |
| `status` | content | 1 | 2 | 1* |
| `alert` | content | — | 2 | 1* |
| `log` | content | — | 1 | 1* |
| `marquee` | content | — | 1 | 1* |
| `timer` | content | — | 1 | 1* |
| `math` | content | — | 3 | 1* |
| `note` | content | — | 2 | 1* |
| `article` | content | — | 1 | 1* |
| `definition` | content | — | 2 | 1* |
| `term` | content | — | 1 | 1* |
| `banner` | landmark | — | 1 | 1* |
| `main` | landmark | — | 1 | 1* |
| `navigation` | landmark | — | 1 | 1* |
| `complementary` | landmark | — | 1 | 1* |
| `contentinfo` | landmark | — | 1 | 1* |
| `search` | landmark | — | 1 | 1* |
| `form` | landmark | — | 1 | 1* |
| `region` | landmark | — | 1 | 1* |
| `unknown` | content | 1 | 6 | 1 |

## Semantic actions

| Action | UIA | AT-SPI | AX |
|---|---|---|---|
| `press` | 4 | 7 | 1 |
| `toggle` | 1 | 1 | 1 |
| `check` | composite | composite | composite |
| `uncheck` | composite | composite | composite |
| `expand` | 1 | 2 | 7 |
| `collapse` | 1 | 2 | 8 |
| `select` | 3 | 7 | 6 |
| `set_value` | 3 | 2 | 1 |
| `focus` | 1 | 1 | 1 |
| `increment` | 1 | 1 | 1 |
| `decrement` | 1 | 1 | 1 |
| `scroll` | 2 | 3 | 3 |
| `scroll_into_view` | 2 | 1 | 1 |
| `show_menu` | 2 | 2 | 2 |
| `confirm` | — | — | 1 |
| `cancel` | — | — | 2 |
| `raise` | — | — | 1 |
| `close_window` | 1 | — | 1 |
| `move_window` | 2 | 1 | 1 |
| `resize_window` | 2 | 1 | 1 |
| `minimize_window` | 1 | — | 1 |
| `maximize_window` | 1 | — | 1 |
| `restore_window` | 1 | — | 2 |

## Keys

| OS | Keys with a native code |
|---|---|
| Windows | 114 / 114 |
| Linux X11 | 114 / 114 |
| Linux Wayland / libei | 114 / 114 |
| macOS | 103 / 114 |

## Input and capture routes

| Route | OS | Kinds | Effects | Requires | Background | Notes |
|---|---|---|---|---|---|---|
| `win_sendinput` | windows | keyboard, pointer | focus_steal, cursor_move | foreground_window, keyboard_focus_verified, same_or_lower_integrity | no |  |
| `win_sendinput_unicode` | windows | text | focus_steal | foreground_window, keyboard_focus_verified, same_or_lower_integrity | no |  |
| `win_wm_char_edit` | windows | text | none | native_edit_control | yes |  |
| `win_postmessage` | windows | pointer, keyboard | none | win32_classic_window | yes |  |
| `win_synthetic_pointer` | windows | pointer | none | window_unoccluded | yes |  |
| `mac_cgevent_hid` | macos | keyboard, pointer | focus_steal, cursor_move | tcc_accessibility, foreground_window | no |  |
| `mac_cgevent_pid` | macos | keyboard | none | tcc_accessibility, keyboard_focus_verified | yes |  |
| `mac_skylight_pid` | macos | keyboard, pointer | none | tcc_accessibility | yes | private SPI |
| `mac_cgevent_unicode_pid` | macos | text | none | tcc_accessibility, keyboard_focus_verified | yes |  |
| `mac_paste` | macos | text | clipboard_write | tcc_accessibility | yes |  |
| `x11_xtest` | linux/x11 | keyboard, pointer, text | focus_steal, cursor_move | foreground_window, keyboard_focus_verified | no |  |
| `x11_xsendevent` | linux/x11 | keyboard, pointer | none | toolkit_accepts_send_event | yes |  |
| `x11_xi2_mpx` | linux/x11 | keyboard, pointer | none | real_xorg, uinput_access | yes |  unproven |
| `x11_xtest_keymap` | linux/x11 | text | focus_steal | foreground_window, keyboard_focus_verified | no |  |
| `x11_ibus_compose` | linux/x11 | text | focus_steal | ibus_context, foreground_window | no |  |
| `x11_pty` | linux | text | none | terminal_target | yes |  |
| `wl_virtual_pointer` | linux/wayland | pointer | cursor_move | compositor_protocol | no |  |
| `wl_virtual_keyboard` | linux/wayland | keyboard, text | none | compositor_protocol, keyboard_focus_verified | no |  |
| `libei_portal` | linux/wayland | keyboard, pointer, text | cursor_move | portal_consent | no |  |
| `mutter_remote_desktop` | linux/wayland | keyboard | none | gnome_session | no |  |
| `kwin_input_gate` | linux/wayland | keyboard, pointer | focus_steal | helper_installed, opt_in, foreground_window | no |  unproven |
| `hyprland_plugin` | linux/wayland | keyboard, pointer | focus_steal, cursor_move | helper_installed | yes |  unproven |
| `wtype` | linux/wayland | keyboard, text | none | compositor_protocol | no |  |
| `win_wgc` | windows | capture | none | — | no |  |
| `win_printwindow` | windows | capture | none | — | no |  |
| `win_dxgi_duplication` | windows | capture | none | — | no |  |
| `win_bitblt` | windows | capture | none | — | no |  |
| `mac_sck` | macos | capture | none | tcc_screen_recording | no |  |
| `mac_screencapture_cli` | macos | capture | none | tcc_screen_recording | no |  |
| `mac_skylight_window_list` | macos | capture | none | tcc_screen_recording, opt_in | no | private SPI |
| `x11_getimage` | linux/x11 | capture | none | — | no |  |
| `x11_composite_redirect` | linux/x11 | capture | none | — | no |  |
| `wl_ext_image_copy` | linux/wayland | capture | none | compositor_protocol | no |  |
| `wl_ext_toplevel_capture` | linux/wayland | capture | none | compositor_protocol | no |  |
| `wl_wlr_screencopy` | linux/wayland | capture | none | compositor_protocol | no |  |
| `kwin_screenshot2` | linux/wayland | capture | none | opt_in | no |  |
| `hyprland_toplevel_export` | linux/wayland | capture | none | — | no |  unproven |
| `portal_screenshot` | linux/wayland | capture | none | portal_consent | no |  |

## Window layer

Routes per window system; `✗` is unsupported (`os` or `compositor`).

| Subject | Windows | Linux X11 | Linux Wayland | macOS |
|---|---|---|---|---|
| `activate` | uia_set_focus, win32_foreground, win32_attach_input | ewmh_active_window, x11_core_focus | wlr_activate, plasma_activate*, ✗ compositor | ax_raise, appkit_activate* |
| `close` | uia_window_close, win32_wm_close | ewmh_close, icccm_delete | wlr_close, plasma_close*, key_chord_close* | ax_close_button |
| `minimize` | uia_minimize, win32_show_minimize | icccm_iconify, ✗ os | wlr_minimize, plasma_minimize*, ✗ compositor | ax_minimized |
| `maximize` | uia_maximize, win32_show_maximize | ewmh_maximize, ✗ os | wlr_maximize, plasma_maximize*, ✗ compositor | ax_zoom_button* |
| `restore` | uia_restore, win32_show_restore | ewmh_restore | wlr_restore, plasma_restore*, ✗ compositor | ax_unminimize |
| `move_resize` | uia_transform, win32_set_window_pos | ewmh_moveresize, x11_configure | ✗ os | ax_position_size |
| `open` | desktop_service | desktop_service | desktop_service | desktop_service |
| `foreground` | win32_foreground_window | ewmh_active_window_read, x11_input_focus | wlr_state_activated, plasma_state_active*, atspi_window_activate | appkit_frontmost |
| `window_app` | win32_process_image | atspi_application_name, x11_wm_class | atspi_application_name, wlr_app_id | appkit_running_application |
| `focused_element` | uia_focused, win32_gui_thread | atspi_focus_tracked, atspi_focus_search, atspi_focus_descendant | atspi_focus_tracked, atspi_focus_search, atspi_focus_descendant | ax_focused |
| `clipboard_read_text` | win32_clipboard_read | x11_selection_read | data_control_read, portal_clipboard_read, ✗ os | appkit_pasteboard_read* |
| `clipboard_write_text` | win32_clipboard_write | x11_selection_own | data_control_write, portal_clipboard_write | appkit_pasteboard_write |
| `hover` | win_sendinput, win_postmessage* | x11_xtest | wl_virtual_pointer, libei_portal | mac_cgevent_hid |

## Search and menus

| | UIA | AT-SPI | AX |
|---|---|---|---|
| native search | role, name, state | walk | walk |
| menu bar | window | window | application |
| menu close | accessibility | key | accessibility |
