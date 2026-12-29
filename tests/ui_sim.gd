# Headless control checks with equivalent geometry. No game scenes or resources.
extends SceneTree

func _initialize():
    exercise.call_deferred()

func exercise():
    var main := Control.new()
    root.add_child(main)
    var steam := Button.new()
    var lan := Button.new()
    main.add_child(steam)
    main.add_child(lan)
    for i in 100:
        lan.visible = i % 2 == 1
        steam.visible = not lan.visible
        var active := lan if lan.visible else steam
        active.grab_focus()
        if steam.is_visible_in_tree() == lan.is_visible_in_tree() or root.gui_get_focus_owner() != active:
            quit(2)
            return
    var page := Control.new()
    main.add_child(page)
    var scroll := ScrollContainer.new()
    scroll.position = Vector2(48,92)
    scroll.size = Vector2(1144,658)
    scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
    scroll.follow_focus = true
    page.add_child(scroll)
    var body := VBoxContainer.new()
    body.size_flags_horizontal = Control.SIZE_EXPAND_FILL
    scroll.add_child(body)
    for i in 20:
        var label := Label.new()
        label.text = '房主已开放续玩大厅。请手动加入并确认角色。'.repeat(8)
        label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
        label.add_theme_font_size_override('font_size',23)
        body.add_child(label)
    var edit := LineEdit.new()
    edit.text = '我'.repeat(72)
    body.add_child(edit)
    var footer := HBoxContainer.new()
    page.add_child(footer)
    footer.position = Vector2(48,858)
    footer.size = Vector2(1144,62)
    for caption in ['返回房间','刷新角色','确认角色并加入']:
        var btn := Button.new()
        btn.text = caption
        btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
        footer.add_child(btn)
    await process_frame
    await process_frame
    edit.grab_focus()
    await process_frame
    await process_frame
    if scroll.scroll_vertical <= 0 or body.size.x > scroll.size.x or scroll.get_rect().intersects(footer.get_rect()):
        push_error('scroll/focus overlap')
        quit(3)
        return
    for i in range(2):
        if footer.get_child(i).get_rect().intersects(footer.get_child(i+1).get_rect()):
            quit(4)
            return
    page.hide()
    lan.grab_focus()
    if root.gui_get_focus_owner() != lan:
        quit(5)
        return
    print('PASS menu switches=100, focus restored, scroll=',scroll.scroll_vertical,', long Chinese rows=20, footer=3')
    main.free()
    quit(0)
