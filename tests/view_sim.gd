# Headless Godot 4.8 view checks with equivalent geometry and real Control/signal lifetimes.
# No game scenes, save data, network, or production C# assembly loaded here.
extends SceneTree

var failed := []
var submitted := 0
var closed := 0

func check(ok:bool, message:String) -> void:
    if not ok:
        failed.append(message)
        push_error(message)

func fit(w:float, h:float, w0:float, h0:float, top:float, bottom:float, percent:int) -> Vector3:
    var space:float = max(0.0, h - top - bottom)
    var limit:float = min(max(0.0, w - 32.0) / w0, max(0.0, space - 24.0) / h0)
    var s:float = min(limit, min(1.15, limit) * float(clamp(percent, 50, 150)) / 100.0)
    return Vector3((w - w0 * s) / 2.0, top + (space - h0 * s) / 2.0, s)

func place(w:float, h:float, bw:float, bh:float, corner:int, u:float, v:float, cap:float) -> Vector3:
    var top:float = min(128.0, h * 0.50)
    var bottom:float = min(110.0, h * 0.35)
    var margin:float = min(16.0, w * 0.1)
    var fit_scale:float = min((w - 2.0 * margin) / max(1.0, bw), (h - top - bottom) / max(1.0, bh))
    var s:float = min(cap, fit_scale)
    var x:float = clamp(u * w if u >= 0.0 else (margin if corner % 2 == 0 else w), margin, max(margin, w - margin - bw * s))
    if x < min(w * 0.34, 360.0):
        top = max(top, h * 0.38)
        fit_scale = min((w - 2.0 * margin) / max(1.0, bw), (h - top - bottom) / max(1.0, bh))
        s = min(cap, fit_scale)
    var y:float = clamp(v * h if v >= 0.0 else (0.0 if corner < 2 else h), top, max(top, h - bottom - bh * s))
    return Vector3(x, y, s)

func _initialize():
    exercise.call_deferred()

func make_home(vp:SubViewport, scale_percent:int) -> Control:
    var holder := Control.new()
    holder.size = Vector2(1220, 672)
    vp.add_child(holder)
    var f := fit(float(vp.size.x), float(vp.size.y), 1220.0, 672.0, 116.0, 110.0, scale_percent)
    holder.scale = Vector2(f.z, f.z)
    holder.position = Vector2(f.x, f.y)
    # heading, three compact cards, summary/action row, quick friend row
    var heading := Label.new()
    heading.text = "同行  /  直连大厅 · 很长的中文标题用于检查截断与边界不重叠"
    heading.position = Vector2(48, 26); heading.size = Vector2(700, 64)
    heading.clip_text = true; heading.text_overrun_behavior = TextServer.OVERRUN_TRIM_ELLIPSIS
    holder.add_child(heading)
    for i in range(3):
        var block := Panel.new()
        block.position = Vector2(48 + i * 382, 142); block.size = Vector2(359, 198)
        holder.add_child(block)
        var hint := Label.new()
        hint.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART; hint.max_lines_visible = 2
        hint.clip_text = true; hint.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
        hint.text = "很长的中文说明文字用于确认在紧凑卡片中不会溢出卡片边界与相邻按钮"
        hint.position = Vector2(48 + i * 382 + 20, 156); hint.size = Vector2(319, 76)
        holder.add_child(hint)
        var btn := Button.new()
        btn.clip_text = true; btn.text_overrun_behavior = TextServer.OVERRUN_TRIM_ELLIPSIS
        btn.text = ["创建房间", "加入房间", "联机设置"][i]
        btn.position = Vector2(48 + i * 382 + 20, 256); btn.size = Vector2(319, 66)
        holder.add_child(btn)
    var summary := Label.new()
    summary.text = "最近对局    第 3 幕 · 第 48 层    4 人    12-26 07:40    很长的中文对局名称用于验证截断不会覆盖按钮"
    summary.position = Vector2(48, 354); summary.size = Vector2(1120, 42)
    summary.clip_text = true; summary.text_overrun_behavior = TextServer.OVERRUN_TRIM_ELLIPSIS
    holder.add_child(summary)
    for i in range(3):
        var action := Button.new()
        action.clip_text = true; action.text_overrun_behavior = TextServer.OVERRUN_TRIM_ELLIPSIS
        action.text = ["继续上局", "存档管理 · 回溯与备份", "网络诊断 / 模组检查"][i]
        action.position = Vector2(48 + i * 382, 408); action.size = Vector2(359, 58)
        holder.add_child(action)
    var caption := Label.new()
    caption.text = "最近好友快捷加入 · 仅本机昵称，不显示地址"
    caption.position = Vector2(48, 498); caption.size = Vector2(1124, 36)
    caption.clip_text = true
    holder.add_child(caption)
    for i in range(5):
        var friend := Button.new()
        friend.clip_text = true; friend.text_overrun_behavior = TextServer.OVERRUN_TRIM_ELLIPSIS
        friend.text = "这是一个很长的中文好友昵称 %d · 12-26 07:40" % i
        friend.custom_minimum_size.y = 54
        friend.position = Vector2(48 + i * 228, 546); friend.size = Vector2(212, 56)
        holder.add_child(friend)
    var note := Label.new()
    note.text = "选择好友后先检查房间，再尝试加入。此处不显示地址。"
    note.position = Vector2(48, 618); note.size = Vector2(1124, 34)
    holder.add_child(note)
    return holder

func exercise():
    await confirmation_windows()
    # A wrapped VBox heading must retain its line height when a long name replaces a short one.
    var wait_box := VBoxContainer.new()
    wait_box.size = Vector2(564,112)
    root.add_child(wait_box)
    var wait_name := Label.new()
    wait_name.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
    wait_name.max_lines_visible = 2
    wait_name.add_theme_font_size_override("font_size",24)
    wait_box.add_child(wait_name)
    for nick in ["队友", "长".repeat(24), "队友"]:
        wait_name.text = nick + "  ·  已等待 50 秒"
        await process_frame
        await process_frame
        check(wait_name.size.y >= 20 and wait_name.size.y <= 112, "collapsed or overflowing team wait title")
    wait_box.free()
    # 1. Compact home geometry across resolutions and independent scale percentages.
    for res in [[800, 600], [1280, 720], [1366, 768], [1920, 1080], [2560, 1080], [3840, 2160]]:
        for percent in [80, 100, 120]:
            var vp := SubViewport.new()
            vp.size = Vector2i(res[0], res[1])
            root.add_child(vp)
            var holder := make_home(vp, percent)
            var f := fit(float(res[0]), float(res[1]), 1220.0, 672.0, 116.0, 110.0, percent)
            check(f.z > 0.0 and f.x >= 0.0 and f.y >= 0.0 and f.x + 1220.0 * f.z <= float(res[0]) + 0.01 and f.y + 672.0 * f.z <= float(res[1]) - 110.0 + 0.01, "home bounds at %s/%d" % [str(res), percent])
            var cards := holder.get_children()
            check(cards.size() >= 18, "compact home children")
            # Ensure action/friend controls do not intersect one another.
            var rects:Array[Rect2] = []
            for child in holder.get_children():
                if child is Button or child is Label:
                    rects.append(Rect2(child.position, child.size))
            for i in range(rects.size()):
                for j in range(i + 1, rects.size()):
                    check(not rects[i].intersects(rects[j]), "button/label overlap at %s/%d: %s and %s" % [str(res), percent, rects[i], rects[j]])
            vp.free()

    # 2. HUD independent scale placement remains inside the viewport, including drag ratios.
    for res in [[320, 180], [480, 320], [800, 600], [1280, 720], [1920, 1080], [3840, 2160]]:
        for cap in [0.7, 1.0, 1.3]:
            for corner in [0, 1, 2, 3]:
                for uv in [-1.0, 0.0, 0.4, 1.5]:
                    var p := place(float(res[0]), float(res[1]), 174.0, 40.0, corner, uv, uv, cap)
                    check(p.z > 0.0 and p.z <= cap + 0.001, "hud scale cap %s/%s/%s" % [str(res), str(cap), str(uv)])
                    check(p.x >= 0.0 and p.y >= min(128.0, res[1] * 0.50) - 0.01, "hud top-left %s/%s/%s" % [str(res), str(cap), str(uv)])
                    check(p.x + 174.0 * p.z <= res[0] + 0.01 and p.y + 40.0 * p.z <= res[1] - min(110.0, res[1] * 0.35) + 0.01, "hud bounds %s/%s/%s" % [str(res), str(cap), str(uv)])

    # 3. Input/focus/long Chinese/scroll/footer checks with actual Godot controls.
    var page := Control.new()
    page.size = Vector2(1240, 944)
    root.add_child(page)
    var scroll := ScrollContainer.new()
    scroll.position = Vector2(48, 92); scroll.size = Vector2(1144, 658)
    scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
    scroll.follow_focus = true
    page.add_child(scroll)
    var body := VBoxContainer.new()
    body.size_flags_horizontal = Control.SIZE_EXPAND_FILL
    scroll.add_child(body)
    for i in range(20):
        var l := Label.new()
        l.text = "模组检查与网络诊断说明：这是一段很长的中文文本用于验证自动换行、滚动与焦点跟随。".repeat(3)
        l.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
        l.add_theme_font_size_override("font_size", 23)
        body.add_child(l)
    var edit := LineEdit.new()
    edit.text = "我".repeat(72); edit.max_length = 72
    body.add_child(edit)
    var footer := HBoxContainer.new()
    footer.position = Vector2(48, 858); footer.size = Vector2(1144, 62)
    page.add_child(footer)
    for caption in ["返回", "开局检查（仅本机）", "检查模组差异"]:
        var b := Button.new(); b.text = caption; b.size_flags_horizontal = Control.SIZE_EXPAND_FILL; footer.add_child(b)
    await process_frame
    await process_frame
    edit.text_submitted.connect(func(t): submitted += 1)
    edit.grab_focus()
    await process_frame
    await process_frame
    check(root.gui_get_focus_owner() == edit, "input focus not acquired")
    check(scroll.scroll_vertical > 0 and body.size.x <= scroll.size.x + 0.01, "long Chinese scroll growth")
    check(not scroll.get_rect().intersects(footer.get_rect()), "scroll overlapped footer")
    for i in range(2):
        check(not footer.get_child(i).get_rect().intersects(footer.get_child(i + 1).get_rect()), "footer overlap")
    edit.text_submitted.emit("长中文快捷语：准备好了")
    check(submitted == 1, "chat submit signal")
    edit.release_focus()
    check(root.gui_get_focus_owner() == null, "chat focus not released")
    page.free()

    # 4. Page lifecycle: repeated compact home creation/free and signal balance.
    var before_nodes := get_node_count()
    var viewport_signals := root.size_changed.get_connections().size()
    closed = 0
    for i in range(200):
        var vp := SubViewport.new()
        vp.size = Vector2i(1280, 720)
        root.add_child(vp)
        var holder := make_home(vp, [80, 100, 120][i % 3])
        var timer := Timer.new()
        timer.one_shot = true
        vp.add_child(timer)
        var fit_cb := func(): holder.position = Vector2(0, 0)
        vp.size_changed.connect(fit_cb)
        timer.timeout.connect(fit_cb)
        timer.start(0.01)
        vp.tree_exiting.connect(func():
            if vp.size_changed.is_connected(fit_cb): vp.size_changed.disconnect(fit_cb)
            if timer.timeout.is_connected(fit_cb): timer.timeout.disconnect(fit_cb)
            closed += 1)
        vp.free()
    await process_frame
    await process_frame
    check(closed == 200, "lifecycle exit count")
    check(get_node_count() == before_nodes, "node leak after 200 view pages")
    check(root.size_changed.get_connections().size() == viewport_signals, "viewport signal leak")

    if failed.is_empty():
        print("PASS view layout resolutions=6 scales=3; hud caps=3 corners=4; long_chinese_focus=true; lifecycle=200 signals=0")
        quit(0)
    else:
        print("FAIL view errors=", failed.size(), " first=", failed[0])
        quit(1)

# Native Window/AcceptDialog layout, complementing the source-linked request tests.
func confirmation_windows():
    root.gui_embed_subwindows = true
    for viewport in [Vector2i(480,320), Vector2i(800,600), Vector2i(1920,1080)]:
        root.size = viewport
        await process_frame
        for unlock in [true, false]:
            var dialog := ConfirmationDialog.new()
            dialog.title = "原版 / 模组共用解锁进度" if unlock else "按主机版本同步模组"
            var buttons := [dialog.get_ok_button(), dialog.get_cancel_button()]
            buttons[0].text = "立即合并一次" if unlock else "确认调整并获取"
            buttons[1].text = "取消"
            var body := VBoxContainer.new()
            body.add_theme_constant_override("separation",12)
            dialog.add_child(body)
            var note := RichTextLabel.new()
            note.bbcode_enabled = false
            note.selection_enabled = true
            note.scroll_active = true
            note.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
            note.size_flags_vertical = Control.SIZE_EXPAND_FILL
            note.add_theme_font_size_override("normal_font_size",20)
            note.add_theme_stylebox_override("normal", confirmation_plate(16,12))
            note.text = "关闭其他游戏实例后操作。首次与每次有变更的写入均保留原文件备份。".repeat(40) + "\n备份目录：fixture://" + "a".repeat(1200) + "/progress.save"
            body.add_child(note)
            if unlock:
                buttons.append(dialog.add_button("关闭自动共用",false,"disable"))
            else:
                var source := OptionButton.new()
                source.fit_to_longest_item = false
                source.clip_text = true
                source.add_item("从主机获取准确版本（无需Steam）")
                source.add_item("从Steam创意工坊获取（仍需与主机文件一致）")
                body.add_child(source)
                buttons.append(source)
            for button in buttons:
                button.add_theme_font_size_override("font_size",19 if button is OptionButton else 20)
                button.add_theme_stylebox_override("normal",confirmation_plate(12,9))
            root.add_child(dialog)
            dialog.min_size = Vector2i(mini(900,viewport.x-32),mini(500,viewport.y-80))
            dialog.popup_centered(dialog.min_size)
            for i in range(5): await process_frame
            var bounds := Rect2(Vector2.ZERO,dialog.size)
            var window := Rect2i(dialog.position,dialog.size)
            check(Rect2i(Vector2i.ZERO,viewport).encloses(window) and dialog.position.y >= 30,"window outside viewport: " + str(window))
            var scroll := note.get_v_scroll_bar()
            check(bounds.encloses(note.get_global_rect()) and note.size.y > 60 and scroll.max_value > scroll.page and scroll.page > 0,"no visible scroll area")
            scroll.value = scroll.max_value
            await process_frame
            check(scroll.value > 0 and is_equal_approx(scroll.value + scroll.page,scroll.max_value),"path end unreachable")
            var occupied := [note.get_global_rect()]
            for button in buttons:
                var rect:Rect2 = button.get_global_rect()
                check(button.is_visible_in_tree() and not button.disabled and bounds.encloses(rect) and rect.size.y >= 32 and rect.size.x >= 48,"unreachable action " + str(rect))
                for prior in occupied: check(not prior.intersects(rect),"dialog controls overlap")
                occupied.append(rect)
            print("OBSERVE native ",dialog.title," viewport=",viewport," window=",window," body/buttons=",occupied," scroll_end=",scroll.value)
            dialog.free()
    await process_frame

func confirmation_plate(x:int,y:int) -> StyleBoxFlat:
    var plate := StyleBoxFlat.new()
    plate.content_margin_left = x
    plate.content_margin_right = x
    plate.content_margin_top = y
    plate.content_margin_bottom = y
    return plate
