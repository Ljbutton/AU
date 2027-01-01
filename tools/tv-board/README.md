# Board: the tournament on a Fire TV

A small Android TV app that finds The Button on the PC and shows its TV board full screen. The board itself is a page The
Button serves (`src/TournamentTracker.AppCore/ui/tv.html`), so a new look comes with The Button, not with this app.

- `Finder.java` asks the network for the PC (`TvServer.cs` answers on UDP 8790) and remembers where it was.
- `BoardActivity.java` shows the page in a WebView, looks for the PC again when it's gone, and keeps the TV awake while a
  lobby is open. Behind another app it stops asking the PC.
- `build.sh` builds `board.apk` (Linux: aapt, dalvik-exchange, zipalign, apksigner, a JDK, `android.jar`). The signing key isn't in
  this repository: the TV only takes an update signed with the same one.

Install: `adb install -r board.apk`. Then switch on Settings → TV board in The Button, open Board on the TV, and press Allow.
