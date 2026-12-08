# Step 2 — registry trees as plain data. A tree is {relative key path: {value name: [type, data]}}; "" is the key itself.
import winreg

HKCU, HKLM = winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE
_T = {winreg.REG_SZ: "string", winreg.REG_EXPAND_SZ: "expand", winreg.REG_DWORD: "dword", winreg.REG_QWORD: "qword",
      winreg.REG_BINARY: "binary", winreg.REG_MULTI_SZ: "multi", winreg.REG_NONE: "none"}
_N = {v: k for k, v in _T.items()}
_VIEW = winreg.KEY_WOW64_64KEY


def _open(path, hive=HKCU, access=winreg.KEY_READ):
    return winreg.OpenKey(hive, path, 0, access | _VIEW)


def exists(path, hive=HKCU):
    try:
        _open(path, hive).Close(); return True
    except FileNotFoundError:
        return False


def subkeys(path, hive=HKCU):
    try:
        k = _open(path, hive)
    except (FileNotFoundError, PermissionError):
        return []
    out, i = [], 0
    while True:
        try:
            out.append(winreg.EnumKey(k, i)); i += 1
        except OSError:
            break
    k.Close()
    return out


def values(path, hive=HKCU):
    try:
        k = _open(path, hive)
    except (FileNotFoundError, PermissionError):
        return None
    out, i = {}, 0
    while True:
        try:
            n, d, t = winreg.EnumValue(k, i); i += 1
        except OSError:
            break
        kind = _T.get(t, "type%d" % t)
        if isinstance(d, bytes):
            d = d.hex()
        out[n] = [kind, d]
    k.Close()
    return out


def read_tree(path, hive=HKCU):
    v = values(path, hive)
    if v is None:
        return None
    tree = {"": v}
    for s in subkeys(path, hive):
        sub = read_tree(path + "\\" + s, hive) or {"": {}}
        for rel, vals in sub.items():
            tree[s + ("\\" + rel if rel else "")] = vals
    return tree


def delete_tree(path, hive=HKCU):
    if not exists(path, hive):
        return
    for s in subkeys(path, hive):
        delete_tree(path + "\\" + s, hive)
    winreg.DeleteKeyEx(hive, path, _VIEW, 0)


def set_value(path, name, kind, data, hive=HKCU):
    k = winreg.CreateKeyEx(hive, path, 0, winreg.KEY_WRITE | _VIEW)
    t = _N[kind] if kind in _N else int(kind[4:])
    if kind in ("binary", "none") or kind.startswith("type"):
        data = bytes.fromhex(data) if isinstance(data, str) else (data or b"")
    winreg.SetValueEx(k, name, 0, t, data)
    k.Close()


def write_tree(path, tree, hive=HKCU):
    for rel in sorted(tree):
        key = path + ("\\" + rel if rel else "")
        winreg.CreateKeyEx(hive, key, 0, winreg.KEY_WRITE | _VIEW).Close()
        for name, (kind, data) in tree[rel].items():
            set_value(key, name, kind, data, hive)
