# Exercise equivalent Godot signal lifetimes without the game, its save data or a native LAN session.
extends SceneTree

var closed := 0
var changed := 0

func _initialize():
    exercise.call_deferred()

func note():
    changed += 1

func exercise():
    var viewport := root
    var before := viewport.size_changed.get_connections().size()
    var nodes_before := get_node_count()
    for i in range(500):
        var layer := CanvasLayer.new()
        viewport.add_child(layer)
        var box := VBoxContainer.new()
        layer.add_child(box)
        box.mouse_filter = Control.MOUSE_FILTER_IGNORE
        var timer := Timer.new()
        layer.add_child(timer)
        var button := Button.new()
        box.add_child(button)
        var modal := Control.new()
        layer.add_child(modal)
        var fit := func(): box.position = Vector2(16,128)
        var toggle := func(): layer.visible = not modal.visible
        viewport.size_changed.connect(fit)
        box.resized.connect(fit)
        timer.timeout.connect(note)
        button.pressed.connect(note)
        modal.visibility_changed.connect(toggle)
        modal.hide()
        if not layer.visible:
            quit(1)
            return
        modal.show()
        if layer.visible:
            quit(1)
            return
        layer.visible = true
        timer.timeout.emit()
        button.pressed.emit()
        box.tree_exiting.connect(func():
            viewport.size_changed.disconnect(fit)
            box.resized.disconnect(fit)
            closed += 1)
        layer.tree_exiting.connect(func():
            timer.stop()
            timer.timeout.disconnect(note)
            button.pressed.disconnect(note)
            modal.visibility_changed.disconnect(toggle))
        layer.free()
    var connections := viewport.size_changed.get_connections().size() - before
    var nodes := get_node_count() - nodes_before
    print("UI loops=500 closed=",closed," callbacks=",changed," viewport_delta=",connections," nodes_delta=",nodes)
    quit(0 if closed == 500 and changed == 1000 and connections == 0 and nodes == 0 else 1)
