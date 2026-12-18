"""UE2Unity - capture.py

Reference photos for the comparison bench. Runs inside a full Unreal Editor rendering offscreen, started with
-ExecCmds="py capture.py" (with -ExecutePythonScript the 5.8 editor quits right after the script returns,
before any tick). For each shot it loads the map, puts the
shot's camera on the level viewport and lets the editor render until the warm-up is over (shaders, texture
streaming and eye adaptation settle), then writes a PNG with HighResShot.

Input  (env): UE2UNITY_IN  = shots json:
                {"width": 1280, "height": 720, "warmupSeconds": 20, "minFrames": 90,
                 "shots": [{"map": "/Game/.../Map", "name": "cima", "file": "Map_cima",
                            "pos": [x, y, z],            # UE cm
                            "forward": [x, y, z], "up": [x, y, z],   # UE axes
                            "hfov": 90}]}
              UE2UNITY_OUT = folder for the PNGs (and capture.log, tailed by Unity)
"""
import json
import os
import time
import traceback

import unreal

_LOG = None


def _write(level, msg):
    if _LOG:
        _LOG.write("%s|%s\n" % (level, msg))
        _LOG.flush()


def log(msg):
    unreal.log("[UE2Unity] " + msg)
    _write("I", msg)


def error(msg):
    unreal.log_error("[UE2Unity] " + msg)
    _write("E", msg)


class Bench:
    def __init__(self, cfg, out_dir):
        self.cfg = cfg
        self.out = out_dir
        self.w = int(cfg.get("width", 1280))
        self.h = int(cfg.get("height", 720))
        self.warm = float(cfg.get("warmupSeconds", 20))
        self.min_frames = int(cfg.get("minFrames", 90))
        self.shots = list(cfg["shots"])
        self.i = -1
        self.map = None
        self.t0 = 0.0
        self.frames = 0
        self.handle = None
        self.shot_requested = None
        self.photo = None
        self.done = False
        self.busy = False   # load_map pumps Slate, which calls tick() again from inside start_shot

    # --- helpers -------------------------------------------------------------------------------
    def world(self):
        return unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem).get_editor_world()

    def start_shot(self):
        s = self.shots[self.i]
        if s["map"] != self.map:
            log("map %s" % s["map"])
            unreal.EditorLoadingAndSavingUtils.load_map(s["map"])
            self.map = s["map"]
            self.finish_loading()
            # Everything at full resolution: the photo is compared pixel by pixel.
            for cmd in ("r.Streaming.FullyLoadUsedTextures 1", "r.Streaming.PoolSize 8000",
                        "r.ForceLOD 0", "foliage.ForceLOD 0", "r.ScreenPercentage 100"):
                unreal.SystemLibrary.execute_console_command(self.world(), cmd)
        fwd = unreal.Vector(*s["forward"])
        up = unreal.Vector(*s["up"])
        rot = unreal.MathLibrary.make_rot_from_xz(fwd, up)
        loc = unreal.Vector(*s["pos"])
        # The level viewport itself (not a SceneCapture: captures skip actors hidden in scene captures,
        # Lumen and the sky as the editor shows them). Game view hides icons and gizmos.
        les = unreal.get_editor_subsystem(unreal.LevelEditorSubsystem)
        les.editor_set_game_view(True)
        if hasattr(les, "editor_set_viewport_realtime"):
            les.editor_set_viewport_realtime(True)
        unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem).set_level_viewport_camera_info(loc, rot)
        les.editor_invalidate_viewports()
        self.t0 = time.time()
        self.frames = 0
        self.shot_requested = None
        log("shot %s (%d/%d)" % (s["file"], self.i + 1, len(self.shots)))

    def finish_loading(self):
        """Shaders still compiling draw as the grey default material (and landscapes as a checkerboard):
        block until compilation, async loading and texture streaming are done."""
        fn = getattr(unreal.AutomationLibrary, "finish_loading_before_screenshot", None)
        if fn:
            t = time.time()
            fn()
            log("finished loading in %.1fs" % (time.time() - t))
        else:
            log("AutomationLibrary.finish_loading_before_screenshot missing; relying on the warm-up only")

    def request_photo(self):
        self.finish_loading()
        s = self.shots[self.i]
        path = os.path.join(self.out, s["file"] + ".png").replace("\\", "/")
        if os.path.exists(path):
            os.remove(path)
        unreal.SystemLibrary.execute_console_command(
            self.world(), 'HighResShot %dx%d filename="%s"' % (self.w, self.h, path))
        self.shot_requested = time.time()
        self.photo = path

    def photo_ready(self):
        if os.path.exists(self.photo):
            log("saved %s" % os.path.basename(self.photo))
            return True
        if time.time() - self.shot_requested > 60:
            error("no photo written for %s" % self.photo)
            return True
        return False

    # --- tick ------------------------------------------------------------------------------------
    def tick(self, dt):
        if self.done or self.busy:
            return
        self.busy = True
        try:
            if self.i >= 0:
                self.frames += 1
                if self.shot_requested is None:
                    if self.frames >= self.min_frames and time.time() - self.t0 >= self.warm:
                        self.request_photo()
                    return
                if not self.photo_ready():
                    return
            self.i += 1
            if self.i >= len(self.shots):
                self.stop()
                return
            self.start_shot()
        except Exception:
            error(traceback.format_exc())
            self.stop()
        finally:
            self.busy = False

    def stop(self):
        self.done = True
        if self.handle is not None:
            unreal.unregister_slate_post_tick_callback(self.handle)
        log("capture done")
        _write("D", "exit")
        if _LOG:
            _LOG.close()
        if os.environ.get("UE2UNITY_QUIT") == "1":
            unreal.SystemLibrary.quit_editor()


def main():
    global _LOG
    out_dir = os.environ["UE2UNITY_OUT"]
    os.makedirs(out_dir, exist_ok=True)
    _LOG = open(os.path.join(out_dir, "capture.log"), "w", encoding="utf-8")
    with open(os.environ["UE2UNITY_IN"], encoding="utf-8") as f:
        cfg = json.load(f)
    log("%d shots" % len(cfg["shots"]))
    bench = Bench(cfg, out_dir)
    bench.handle = unreal.register_slate_post_tick_callback(bench.tick)


try:
    main()
except Exception:
    error(traceback.format_exc())
    _write("D", "exit")
    if os.environ.get("UE2UNITY_QUIT") == "1":
        unreal.SystemLibrary.quit_editor()
