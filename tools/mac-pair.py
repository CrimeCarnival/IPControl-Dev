import argparse
import http.client
import ipaddress
import json
import os
import subprocess
import time
from urllib.parse import urlencode


def find_panel():
    output = subprocess.run(
        ["/usr/sbin/lsof", "-nP", "-a", "-iTCP", "-sTCP:LISTEN", "-Fpn"],
        capture_output=True, text=True, check=False
    ).stdout
    pid = None
    for field in output.splitlines():
        if field.startswith("p"):
            pid = field[1:]
        elif pid and field.startswith("n127.0.0.1:"):
            panel = int(field.rsplit(":", 1)[1])
            if not 47478 <= panel <= 47487:
                continue
            name = subprocess.run(
                ["/bin/ps", "-p", pid, "-o", "comm="],
                capture_output=True, text=True, check=False
            ).stdout.strip()
            if os.path.basename(name) in {"IPControl.Agent.bin", "IPControl.Agent"}:
                return panel
    return None


def request(panel, method, path):
    client = http.client.HTTPConnection("127.0.0.1", panel, timeout=12)
    try:
        client.request(method, path, body=b"" if method == "POST" else None)
        response = client.getresponse()
        data = response.read()
        if response.status != 200:
            raise RuntimeError(f"Panel HTTP {response.status} on {path.split('?')[0]}")
        if method == "GET":
            return json.loads(data)
    finally:
        client.close()


def snapshot(panel):
    return request(panel, "GET", "/panel.json")


def connected(state):
    return [peer for peer in state["Devices"] if peer["Connected"]]


def owns_session(state, address, port):
    return any(peer["Host"] == address and peer["Port"] == port
               and peer["DeviceId"] == state["OutgoingId"] for peer in connected(state))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=47477)
    parser.add_argument("--start", action="store_true")
    options = parser.parse_args()
    address = str(ipaddress.IPv4Address(os.environ["SSH_CONNECTION"].split()[0]))
    panel = find_panel()
    if not panel and options.start:
        subprocess.run(["/usr/bin/open", "-g", "/Applications/IPControl Agent.app"], check=True)
        for attempt in range(15):
            time.sleep(0.6)
            panel = find_panel()
            if panel:
                break
    if not panel:
        raise RuntimeError("Mac panel not running on a standard port")
    before = snapshot(panel)
    if before["OutgoingId"] or connected(before) or before["Status"]["IsConnected"]:
        raise RuntimeError("Mac is busy; leaving existing sessions untouched")
    print(f"Mac panel ready. Accessibility trusted: {before['Status']['AccessibilityTrusted']}", flush=True)
    target = urlencode({"host": address, "port": options.port})
    try:
        request(panel, "POST", "/host/connect?" + target)
        time.sleep(3)
        state = snapshot(panel)
        if not owns_session(state, address, options.port) or len(connected(state)) != 1:
            raise RuntimeError("No unique outgoing connection to the Windows SSH client")
        peer = connected(state)[0]
        if "duplex-control" not in peer["Capabilities"] or not state["CanSend"]:
            raise RuntimeError("Duplex capability or file sender missing")
        print("Mac: one outgoing peer, duplex advertised, file route ready.", flush=True)
    finally:
        state = snapshot(panel)
        if owns_session(state, address, options.port):
            request(panel, "POST", "/host/disconnect")
        after = snapshot(panel)
        if after["OutgoingId"] or connected(after) or after["Status"]["IsConnected"]:
            raise RuntimeError("Verify remaining connections manually in the Mac panel")
        print("Mac: disconnected.", flush=True)


if __name__ == "__main__":
    main()
