# DialogueUnframed

Source snapshot for version 2.4.0. The installable release is on Steam Workshop.

[Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3842473463) · [GitHub source](https://github.com/Xillcy2/DialogueUnframed)

The C# implementation is included here. Use the Workshop package for the compiled plugin.

## For mod makers

`DialogueUnframed.Moments` (public, static, call it from your frame callback):

- `bool Show(CharacterId speaker, string name, string text, float seconds)` shows one line, 2 to 12 seconds. False when it is not a good moment.
- `bool ShowScene(CharacterId[] speakers, string[] names, string[] texts, float[] seconds)` shows up to eight lines, the view going straight from one speaker to the next.
- `bool Available`, `bool Busy`, `void Stop()`, `const int Version` (2).

Nothing in the world changes and no conversation is opened.
