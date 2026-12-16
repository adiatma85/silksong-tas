#!/usr/bin/env python3
"""Send a command to the SilksongTAS plugin over loopback UDP and print its status reply.

  tasctl.py start [path/to/script.tas]
  tasctl.py stop | pause | play | toggle | ff | menu | status
  tasctl.py step [n]
  tasctl.py newgame <slot> [steel]
  tasctl.py save-cp <name>
  tasctl.py load-cp <name>
  tasctl.py list-cp
  tasctl.py skip
  tasctl.py state | geo
  tasctl.py drive-start <out.tas> [seed] [checkpoint]
  tasctl.py drive-step <frames> [keys]
  tasctl.py drive-wait | drive-stop
  tasctl.py record-start <out.tas> | record-stop
  tasctl.py warp <scene> [entryGate]
"""
import socket
import sys

PORT = 47774


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__.strip())
        return 2
    cmd = " ".join(sys.argv[1:])
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        s.settimeout(15.0)
        s.sendto(cmd.encode(), ("127.0.0.1", PORT))
        try:
            reply, _ = s.recvfrom(65535)
        except socket.timeout:
            print("no reply (game not running, plugin not loaded, or port changed)", file=sys.stderr)
            return 1
    text = reply.decode()
    print(text)
    return 1 if text.startswith("error") else 0


if __name__ == "__main__":
    sys.exit(main())
