package main

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"time"
)

// DefaultStatusURL (1.1.0, the admin ml8): the player site's read-only answer to "may an account play in several game windows
// right now?" (server rate account.multi_login). "Start another window" shows only while it says yes; without an answer
// (offline, old site, error) the button stays hidden, so a second window can never close the first by surprise.
var DefaultStatusURL = "https://" + NewsHost + "/api/launcher/status"

// MultiWindow is the server's answer.
type MultiWindow struct {
	On         bool `json:"multi_login"`
	MaxWindows int  `json:"max_windows"`
}

// FetchMultiWindow asks the site, waiting at most 6 s. Any problem is an error (treated as "off").
func FetchMultiWindow(c *Config) (MultiWindow, error) {
	var mw MultiWindow
	url := c.StatusURL
	if url == "" {
		url = DefaultStatusURL
	}
	hc := c.HTTP
	if hc == nil {
		hc = http.DefaultClient
	}
	ctx, cancel := context.WithTimeout(context.Background(), 6*time.Second)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, "GET", url, nil)
	if err != nil {
		return mw, err
	}
	req.Header.Set("User-Agent", "gwlauncher/"+Version)
	resp, err := hc.Do(req)
	if err != nil {
		return mw, err
	}
	defer resp.Body.Close()
	if resp.StatusCode != 0 && resp.StatusCode != http.StatusOK { // file:// test answers carry no status
		return mw, fmt.Errorf("status %d", resp.StatusCode)
	}
	if err := json.NewDecoder(io.LimitReader(resp.Body, 4096)).Decode(&mw); err != nil {
		return mw, err
	}
	if !mw.On {
		mw.MaxWindows = 1
	} else if mw.MaxWindows < 2 {
		mw.MaxWindows = 2
	}
	return mw, nil
}
