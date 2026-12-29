extends SceneTree
# Show that a deferred batch reaches the remote socket before the next sender poll.
# Real loopback ENet, no game globals, no public network, no assumption about frame rate.
func _initialize():
    run.call_deferred()

func run():
    var server = ENetConnection.new()
    var client = ENetConnection.new()
    var ip = "127.0.0.1"
    if server.create_host_bound(ip,0,1) != OK or client.create_host_bound(ip,0,1) != OK:
        quit(2);return
    var outbound = client.connect_to_host(ip,server.get_local_port())
    var started = Time.get_ticks_msec()
    var inbound = null
    while Time.get_ticks_msec()-started < 2000:
        var event = server.service(0)
        if event[0] == ENetConnection.EVENT_CONNECT:inbound = event[1]
        client.service(0)
        if inbound and outbound.get_state()==ENetPacketPeer.STATE_CONNECTED:break
        await process_frame
    if not inbound:quit(3);return
    for sender in [client,server]:
        var target = server if sender==client else client
        var peer = outbound if sender==client else inbound
        for i in range(16):
            if peer.send(0,str(i).to_utf8_buffer(),ENetPacketPeer.FLAG_RELIABLE)!=OK:quit(4);return
        if target.service(0)[0]==ENetConnection.EVENT_RECEIVE:quit(5);return
        sender.flush.call_deferred()
        var seen = 0
        var begin = Time.get_ticks_msec()
        while seen<16 and Time.get_ticks_msec()-begin < 1000:
            var event = target.service(0)
            if event[0]==ENetConnection.EVENT_RECEIVE:
                if event[1].get_packet().get_string_from_utf8()!=str(seen):quit(6);return
                seen+=1
            else:await process_frame
        if seen!=16:quit(7);return
    print("PASS ENet deferred flush both directions ordered=16+16 without next sender service")
    quit(0)
