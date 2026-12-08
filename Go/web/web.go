// Package web holds the Moonbase admin page and the files it loads.
package web

import "embed"

// AdminPage is the dashboard HTML shared with Jellyfin.
//
//go:embed Pages/configPage.html
var AdminPage string

//go:embed host.js host.css icon.png fonts/*.woff2
var Files embed.FS

// Moonfin is Moonfin Web, copied in from the Jellyfin plugin's bundle by
// make web-bundle. Without it the folder holds only a placeholder and
// Moonbase serves no web app.
//
//go:embed all:moonfin
var Moonfin embed.FS
