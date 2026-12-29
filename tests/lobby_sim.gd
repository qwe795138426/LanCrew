# Equivalent Godot SVG paths only; not a game-menu FPS or managed-code benchmark.
extends SceneTree

const ICONS := ['users','send','settings-2','play','archive']

func _initialize():
    exercise.call_deferred()

func texture(glyph: String) -> Texture2D:
    var svg := FileAccess.get_file_as_string('res://icons/'+glyph+'.svg')
    var image := Image.new()
    if image.load_svg_from_string(svg.replace('currentColor','#ffffff')) != OK:
        push_error('bad glyph '+glyph)
        return null
    return ImageTexture.create_from_image(image)

func exercise():
    # Deferred startup may precede the first ProcessFrame within frame zero.
    # Anchor to an actual signal before comparing consecutive frame counters.
    await process_frame
    var baseline := []
    var hits := []
    var peaks := []
    for i in 21:
        var cache := {}
        var start := Time.get_ticks_usec()
        for glyph in ICONS:
            cache[glyph] = texture(glyph)
        var cold := Time.get_ticks_usec()-start
        cache.clear()
        var peak := 0
        var previous := Engine.get_process_frames()
        for glyph in ICONS:
            await process_frame
            if previous == Engine.get_process_frames():
                quit(1)
                return
            previous = Engine.get_process_frames()
            start = Time.get_ticks_usec()
            cache[glyph] = texture(glyph)
            peak = maxi(peak,Time.get_ticks_usec()-start)
        start = Time.get_ticks_usec()
        for glyph in ICONS:
            if not cache.get(glyph) is Texture2D:
                quit(2)
                return
        var hot := Time.get_ticks_usec()-start
        if i != 0:
            baseline.append(cold)
            hits.append(hot)
            peaks.append(peak)
    baseline.sort()
    hits.sort()
    peaks.sort()
    print('PASS lobby SVG 5x20 us p50/p95 old=',baseline[9],'/',baseline[18],
        ' lookup=',hits[9],'/',hits[18],' warm_peak=',peaks[9],'/',peaks[18])
    quit(0)
