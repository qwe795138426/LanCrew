# Godot's actual GUI dispatch (the production .NET gesture state is tested in RuntimeTests).
extends SceneTree
var pressed := false
var start := Vector2.ZERO
var origin := Vector2.ZERO
var moving := false
var toggles := 0
var card_clicks := 0
var expired := 0
var tab := Button.new()
var box := VBoxContainer.new()

func _initialize():
    exercise.call_deferred()

func pointer(e):
    if e is InputEventMouseButton and e.button_index == MOUSE_BUTTON_LEFT:
        if e.pressed:
            start = tab.get_global_transform_with_canvas() * e.position
            origin = box.position
            pressed = true
            moving = false
        elif pressed:
            pressed = false
            if not moving:
                tab.button_pressed = not tab.button_pressed
    elif e is InputEventMouseMotion and pressed:
        var delta:Vector2 = tab.get_global_transform_with_canvas() * e.position - start
        moving = moving or delta.length_squared() >= 64
        if moving:
            box.position = origin + delta

func click(at:Vector2,down:bool):
    var event := InputEventMouseButton.new()
    event.button_index = MOUSE_BUTTON_LEFT
    event.button_mask = MOUSE_BUTTON_MASK_LEFT if down else 0
    event.pressed = down
    event.position = at
    event.global_position = at
    root.push_input(event,true)

func exercise():
    var nodes := get_node_count()
    var card := Button.new()
    card.size = Vector2(600,500)
    root.add_child(card)
    card.gui_input.connect(func(e):
        if e is InputEventMouseButton and e.pressed:card_clicks += 1)
    var layer := CanvasLayer.new()
    root.add_child(layer)
    layer.add_child(box)
    box.position = Vector2(40,130)
    box.mouse_filter = Control.MOUSE_FILTER_IGNORE
    box.add_child(tab)
    tab.custom_minimum_size = Vector2(174,40)
    tab.toggle_mode = true
    tab.button_mask = 0
    tab.gui_input.connect(pointer)
    tab.toggled.connect(func(_open):toggles += 1)
    var preview := Label.new()
    preview.mouse_filter = Control.MOUSE_FILTER_IGNORE
    preview.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
    preview.max_lines_visible = 3
    preview.text = "同行：" + "很长的中文消息".repeat(100)
    preview.custom_minimum_size.x = 308
    preview.position = Vector2(20,290)
    layer.add_child(preview)
    var timer := Timer.new()
    timer.one_shot = true
    timer.ignore_time_scale = true
    preview.add_child(timer)
    timer.timeout.connect(func():preview.hide(); expired += 1)
    await process_frame
    await process_frame
    click(Vector2(60,150),true)
    click(Vector2(60,150),false)
    click(Vector2(60,150),true)
    var motion := InputEventMouseMotion.new()
    motion.position = Vector2(320,200)
    motion.global_position = motion.position
    motion.button_mask = MOUSE_BUTTON_MASK_LEFT
    root.push_input(motion,true)
    click(motion.position,false)
    motion = InputEventMouseMotion.new()
    motion.position = Vector2(80,305)
    motion.global_position = motion.position
    root.push_input(motion,true)
    click(Vector2(80,305),true)
    click(Vector2(80,305),false)
    var bounded := preview.size.x <= 308 and preview.size.y > 20 and preview.size.y < 120
    timer.start(.02)
    await create_timer(.1).timeout
    var ok := toggles == 1 and card_clicks == 1 and box.position == Vector2(300,180) and bounded and not preview.visible and expired == 1
    print("GUI toggles=",toggles," drag_end=",box.position," card_clicks=",card_clicks," preview=",preview.size," expired=",expired)
    timer.start(.02)
    layer.free()
    card.free()
    await create_timer(.1).timeout
    print("scene exit expired=",expired," nodes_delta=",get_node_count()-nodes)
    quit(0 if ok and expired == 1 and get_node_count() == nodes else 1)
