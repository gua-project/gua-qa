extends Control

var ui := preload("res://addons/gua/gua_auto_adapter.gd").new()
var screen := "title"
var moving_background := false
var moving_label := false

func _ready() -> void:
	var args := OS.get_cmdline_user_args()
	$Settings/Confirm.visible = "--components" in args
	$Open.set_meta("gua_id", "open-settings-%d" % OS.get_process_id())
	$Open.set_meta("gua_agent_allowed_actions", ["click"])
	$Settings/Heading.set_meta("gua_id", "settings-ready")
	$Open.pressed.connect(_open_settings)
	$Settings/Play.pressed.connect(_start_game)
	$Pause.pressed.connect(_pause_game)
	if "--changed" in args:
		$Settings.color = Color.DARK_GREEN
	moving_background = "--background" in args
	moving_label = "--animate-confirm" in args
	if "--overflow" in args:
		$Settings/Confirm.text = "Confirm and apply the new configuration"
	if "--enabled" in args:
		$Settings/Confirm.disabled = false
	ui.attach(self)
	ui.update(screen)
	if not ui.start_inspector_bridge(int(args[0])):
		get_tree().quit(1)

func _open_settings() -> void:
	screen = "opening"
	$Open.hide()
	$Settings/Heading.hide()
	$Settings.modulate.a = 0.0
	$Settings.show()
	var tween := create_tween()
	tween.tween_property($Settings, "modulate:a", 1.0, 0.2)
	await tween.finished
	screen = "settings"
	if "--blocked" not in OS.get_cmdline_user_args():
		$Settings/Heading.show()

func _start_game() -> void:
	screen = "playing"
	$Settings.hide()
	$Pause.show()

func _pause_game() -> void:
	screen = "paused"
	$Pause.hide()
	$PauseMenu.show()

func _process(_delta: float) -> void:
	# Vary the color every frame without changing any UI bounds.
	if moving_background or moving_label:
		var frame := Engine.get_process_frames()
		var tint := Color(1, float(frame % 32) / 32, float((frame >> 5) % 32) / 32)
		if moving_background:
			RenderingServer.set_default_clear_color(tint)
		if moving_label:
			$Settings/Confirm.modulate = tint
	ui.update(screen)

func _exit_tree() -> void:
	ui.dispose()
