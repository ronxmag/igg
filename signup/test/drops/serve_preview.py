#!/usr/bin/env python3
"""Private local preview of the site with the drop list on (fake account store, the live CSP header).

    python3 test/drops/serve_preview.py <folder with drops-data.js and drops-icons.png> [port]

Needs jinja2 + markupsafe (PYTHONPATH) and psycopg2 importable; nothing touches a real database or mail.
Open http://127.0.0.1:<port>/drops (default port 18093). Local only: binds 127.0.0.1."""
import os
import sys
from wsgiref.simple_server import make_server

SIGNUP = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(SIGNUP, "test", "mail"))
sys.path.insert(0, os.path.join(SIGNUP, "app"))
import test_mail_unit as t  # noqa: E402

CSP = ("default-src 'none'; img-src 'self'; style-src 'self'; script-src 'self'; form-action 'self'; "
       "frame-ancestors 'none'; base-uri 'none'")


def main():
    drops = os.path.realpath(sys.argv[1])
    port = int(sys.argv[2]) if len(sys.argv) > 2 and sys.argv[2].isdigit() else 18093
    origin = "http://127.0.0.1:%d" % port
    app, _ = t.make_app(key=t.KEY, ORIGIN=origin, DROPS_DIR=drops, STATIC_DIR=os.path.join(SIGNUP, "static"),
                        TEMPLATE_DIR=os.path.join(SIGNUP, "templates"))

    no_csp = "--no-csp" in sys.argv      # only for phone-width screenshots through a local iframe (frame-ancestors)

    def with_csp(environ, start):
        def start2(status, headers, exc=None):
            if no_csp:   # the app's own X-Frame-Options would block the iframe too
                return start(status, [h for h in headers if h[0] != "X-Frame-Options"], exc)
            return start(status, list(headers) + [("Content-Security-Policy", CSP)], exc)
        return app(environ, start2)
    print("preview on %s/drops" % origin, flush=True)
    make_server("127.0.0.1", port, with_csp).serve_forever()


if __name__ == "__main__":
    main()
