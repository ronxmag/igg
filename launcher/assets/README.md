# Launcher window art

`igg/` holds the original GodsWar launcher art (IGG, from the retail 2.51 `Launch.exe` bitmap resources; magenta made
transparent). It is embedded in the launcher window (`gui_draw.go`). The art is IGG's: the public GPL export leaves
`igg/` out, and the window then draws its own plain background and buttons.

## @2x / @3x copies (launcher 1.0.7)
`igg/NAME@2x.png` and `igg/NAME@3x.png` are the art upscaled with Real-ESRGAN (ncnn-vulkan v0.2.5.0, model
realesr-animevideov3, run offline outside the repository) and cleaned by `../icons-igg/upscale_cleanup.py` (removes the pink
fringe of the 2008 magenta colour key, snaps alpha). The window uses them on Retina Macs and high-DPI Windows screens
(`gui_draw.go` scaledArt). They are IGG's art too: the public export leaves `igg/` out.
