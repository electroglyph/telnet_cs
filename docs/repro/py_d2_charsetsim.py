"""D2: Send the same crossing CHARSET request to both writer roles."""
import asyncio
import sys
import os
from pathlib import Path
_HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(_HERE / 'stubs'))
sys.path.insert(0, os.environ.get('TELNETLIB3_PATH', '/home/anon/telnetlib3'))
sys.path.insert(0, str(_HERE))
import telnetlib3
from h import make_writer, feed, writes_hex

IAC, SB, SE = telnetlib3.IAC, telnetlib3.SB, telnetlib3.SE
CHARSET = telnetlib3.CHARSET


async def main():
    request = IAC + SB + CHARSET + b'\x01 UTF-8 LATIN-1' + IAC + SE
    for server in (True, False):
        w, t, _ = make_writer(server=server, client=not server)
        if not server:
            client = telnetlib3.TelnetClient(term='unknown')
            w.set_ext_send_callback(cmd=CHARSET, func=client.send_charset)
        w.pending_option[SB + CHARSET] = True
        feed(w, request)
        print('server' if server else 'client', 'writes=', writes_hex(t))


if __name__ == '__main__':
    asyncio.run(main())
