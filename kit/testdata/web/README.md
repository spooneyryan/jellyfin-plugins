# Synthetic web client files

`index.html` is a hand-written page shaped like jellyfin-web's `index.html` (modelled on 10.11.5's): everything in one
`<head>` line, then `</head><body>`, a leftover `<script plugin="...">` tag of the kind a removed plugin can leave in
the file, and `</body></html>` at the end, plus multi-byte text so byte counts differ from character counts. No
jellyfin-web code is copied (it is GPL). `WebHostHarness` (`kit/testsupport/Web`) serves it as the web root's
`index.html`; tests derive the other variants (no `</head>`, no `</body>`, upper-case tags, over 1 MB) from it.
