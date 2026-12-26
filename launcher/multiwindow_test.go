package main

import (
	"net/http"
	"net/http/httptest"
	"testing"
)

func TestFetchMultiWindow(t *testing.T) {
	cases := []struct {
		name   string
		code   int
		body   string
		wantOn bool
		wantN  int
		err    bool
	}{
		{"on", 200, `{"multi_login":true,"max_windows":3}`, true, 3, false},
		{"off", 200, `{"multi_login":false,"max_windows":1}`, false, 1, false},
		{"on without a count", 200, `{"multi_login":true}`, true, 2, false},
		{"site error", 503, `{"error":"unavailable"}`, false, 0, true},
		{"old site (HTML 404)", 404, `<html>Page not found</html>`, false, 0, true},
		{"garbage", 200, `not json`, false, 0, true},
	}
	for _, c := range cases {
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			w.WriteHeader(c.code)
			w.Write([]byte(c.body))
		}))
		mw, err := FetchMultiWindow(&Config{StatusURL: srv.URL, HTTP: srv.Client()})
		srv.Close()
		if (err != nil) != c.err || mw.On != c.wantOn || (!c.err && mw.MaxWindows != c.wantN) {
			t.Errorf("%s: got %+v err=%v", c.name, mw, err)
		}
	}
	// unreachable: an error, never "on"
	if mw, err := FetchMultiWindow(&Config{StatusURL: "http://127.0.0.1:1/x"}); err == nil || mw.On {
		t.Errorf("unreachable: got %+v err=%v", mw, err)
	}
}

// The button is drawn (and clickable) only while the server says yes.
func TestAnotherButtonFollowsServer(t *testing.T) {
	dir := t.TempDir()
	writeState(dir, State{ClientVersion: "1.5.13", ClientRoot: dir, Engine: EngineWine})
	for _, on := range []bool{false, true} {
		a := newGUIApp(&Config{DataDir: dir, Platform: "mac", Version: Version, Engine: EngineWine})
		a.root, a.server, a.multi = dir, "online", MultiWindow{On: on, MaxWindows: 2}
		a.render()
		has := false
		for _, h := range a.buttons {
			if h.id == "another" && h.enabled {
				has = true
			}
		}
		if has != on {
			t.Errorf("multi_login %v: button clickable = %v", on, has)
		}
	}
}
