// Package web embeds the static assets for the cleanyfin-api browser UI.
package web

import "embed"

// Assets holds the embedded HTML, CSS, JavaScript, and SVG files served by the
// hub web interface.
//
//go:embed index.html app.js style.css icon.svg
var Assets embed.FS
