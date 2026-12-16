"""Skopka Studio local API v1. Python 3, standard library only."""
import glob
import json
import os
import socket
import struct
import sys
import time
import uuid
from contextlib import contextmanager


@contextmanager
def _windows(pid):
    import ctypes as c
    import msvcrt
    from ctypes import wintypes as w

    kernel = c.WinDLL("kernel32", use_last_error=True)
    create = kernel.CreateFileW
    create.argtypes = [w.LPCWSTR, w.DWORD, w.DWORD, c.c_void_p, w.DWORD, w.DWORD, w.HANDLE]
    create.restype = w.HANDLE
    name = rf"\\.\pipe\Skopka.Studio.password.v1.{pid}"
    # GENERIC_READ | GENERIC_WRITE, OPEN_EXISTING, SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION
    deadline = time.monotonic() + 2
    while True:
        handle = create(name, 0xC0000000, 0, None, 3, 0x110000, None)
        if handle != w.HANDLE(-1).value:
            break
        error = c.get_last_error()
        if error != 231 or time.monotonic() >= deadline:  # ERROR_PIPE_BUSY
            raise c.WinError(error)
        time.sleep(0.025)
    try:
        actual = w.ULONG()
        if not kernel.GetNamedPipeServerProcessId(w.HANDLE(handle), c.byref(actual)) or actual.value != pid:
            raise PermissionError("Unexpected Studio process")
        fd = msvcrt.open_osfhandle(handle, os.O_BINARY | os.O_RDWR)
    except BaseException:
        kernel.CloseHandle(w.HANDLE(handle))
        raise
    with os.fdopen(fd, "r+b", buffering=0) as stream:
        yield stream


@contextmanager
def _unix(pid):
    uid = os.geteuid()
    paths = glob.glob(f"/tmp/skopka-studio-{uid}-{pid}-*/api.sock")
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as sock:
        sock.settimeout(135)
        for path in paths:
            try:
                sock.connect(path)
                break
            except (FileNotFoundError, ConnectionRefusedError):
                continue
        else:
            raise ConnectionError("Check Studio PID and enable Local API")
        if sys.platform == "darwin":
            import ctypes as c
            peer_uid, gid = c.c_uint(), c.c_uint()
            if c.CDLL(None).getpeereid(sock.fileno(), c.byref(peer_uid), c.byref(gid)):
                raise PermissionError("Unknown socket owner")
            actual_uid = peer_uid.value
            actual = sock.getsockopt(0, 2)  # SOL_LOCAL, LOCAL_PEERPID
        else:
            actual, actual_uid, _ = struct.unpack("iII", sock.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
        if (actual, actual_uid) != (pid, uid):
            raise PermissionError("Unexpected Studio process")
        with sock.makefile("rwb") as stream:
            yield stream


def _read(stream, size):
    result = bytearray()
    while len(result) < size:
        part = stream.read(size - len(result))
        if not part:
            raise ConnectionError("Studio closed the connection")
        result.extend(part)
    return result


class Studio:
    """One client session. Supply the Studio PID shown in Security settings."""

    def __init__(self, pid):
        self.pid = int(pid)
        self._session = str(uuid.uuid4())

    def password(self, **selector):
        return self._request(False, **selector)[1]

    def credential(self, **selector):
        return self._request(True, **selector)

    def token(self, **selector):
        return self._request(False, "token", **selector)[1]

    def public_key(self, **selector):
        return self._request(False, "publicKey", **selector)[1]

    def private_key(self, **selector):
        return self._request(False, "privateKey", **selector)[1]

    def sops_secret(self, project=None, file=None, path=None, *, file_id=None):
        if not isinstance(path, str) or not path.strip():
            raise ValueError("Supply a field path")
        target = {"Kind": "sops", "Path": path}
        if file_id is not None and project is None and file is None:
            attachment = uuid.UUID(str(file_id))
            if not attachment.int:
                raise ValueError("Supply a non-empty file ID")
            target["Id"] = str(attachment)
        elif file_id is None and all(isinstance(s, str) and s.strip() for s in (project, file)):
            target.update(Project=project, File=file)
        else:
            raise ValueError("Supply file_id or both project and file")
        return self._send({"Session": self._session, "Target": target})[1]

    def _request(self, credential, kind=None, *, entry_id=None, project=None, name=None):
        data = {}
        if entry_id is not None and project is None and name is None:
            data["Id"] = str(uuid.UUID(str(entry_id)))
        elif entry_id is None and project and name:
            data.update(Project=project, Name=name)
        else:
            raise ValueError("Supply entry_id or both project and name")
        if kind:
            return self._send({"Session": self._session, "Target": dict(data, Kind=kind)})
        return self._send(dict(data, Session=self._session, Credential=credential))

    def _send(self, data):
        request = json.dumps(data, ensure_ascii=False).encode("utf-8")
        if len(request) > 8192:
            raise ValueError("Request too long")
        connect = _windows if os.name == "nt" else _unix
        with connect(self.pid) as stream:
            frame = struct.pack("<i", len(request)) + request
            if stream.write(frame) != len(frame):
                raise ConnectionError("Incomplete request")
            stream.flush()
            size, = struct.unpack("<i", _read(stream, 4))
            if size == -2:
                raise LookupError("Ambiguous name, use entry_id for entries or file_id for SOPS")
            if size == -1:
                raise PermissionError("Denied, busy or value unavailable")
            length, = struct.unpack("<i", _read(stream, 4))
            if not (0 < size <= 65536 and 0 <= length <= 65536) or (size | length) % 2:
                raise ValueError("Invalid Studio response")
            login = _read(stream, length).decode("utf-16-le")
            raw = _read(stream, size)
            try:
                return login, raw.decode("utf-16-le")
            finally:
                raw[:] = bytes(size)
