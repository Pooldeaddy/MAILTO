# Aspecto del DMG (dmgbuild). Rutas recibidas con -D
app = defines["app"]
files = [app]
symlinks = {"Aplicaciones": "/Applications"}
icon = app + "/Contents/Resources/AppIcon.icns"
background = defines["fondo"]
format = "ULFO"
filesystem = "HFS+"
window_rect = ((200, 200), (600, 428))
default_view = "icon-view"
show_status_bar = show_tab_view = show_toolbar = show_pathbar = show_sidebar = False
icon_size = 120
text_size = 13
icon_locations = {"Mailto.app": (160, 190), "Aplicaciones": (440, 190)}
