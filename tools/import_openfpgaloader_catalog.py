#!/usr/bin/env python3
"""
Reproducible importer for hardware compatibility catalogs from trabucayre/openFPGALoader
(Apache-2.0): cable.hpp, part.hpp, board.hpp, and spiFlashdb.hpp -> catalog/*.json.
"""

from __future__ import annotations

import json
import os
import re
import sys
import urllib.request
from pathlib import Path

RAW_BASE = "https://raw.githubusercontent.com/trabucayre/openFPGALoader/master/src"


def fetch_or_read(name: str, local_dir: Path | None) -> str:
    if local_dir is not None:
        return (local_dir / name).read_text(encoding="utf-8")
    url = f"{RAW_BASE}/{name}"
    req = urllib.request.Request(url, headers={"User-Agent": "FPGALoader-Catalog-Importer/1.0"})
    with urllib.request.urlopen(req, timeout=30) as resp:
        return resp.read().decode("utf-8")


def strip_c_comments(text: str) -> str:
    out: list[str] = []
    i = 0
    n = len(text)
    in_str = False
    while i < n:
        ch = text[i]
        if in_str:
            out.append(ch)
            if ch == "\\" and i + 1 < n:
                out.append(text[i + 1])
                i += 2
                continue
            if ch == '"':
                in_str = False
            i += 1
        elif ch == '"':
            in_str = True
            out.append(ch)
            i += 1
        elif ch == "/" and i + 1 < n and text[i + 1] == "/":
            i += 2
            while i < n and text[i] != "\n":
                i += 1
        elif ch == "/" and i + 1 < n and text[i + 1] == "*":
            i += 2
            while i + 1 < n and not (text[i] == "*" and text[i + 1] == "/"):
                if text[i] == "\n":
                    out.append("\n")
                i += 1
            i += 2
        else:
            out.append(ch)
            i += 1
    return "".join(out)


def split_top_level(text: str, sep: str = ",") -> list[str]:
    parts: list[str] = []
    cur: list[str] = []
    depth_paren = 0
    depth_brace = 0
    in_str = False
    i = 0
    while i < len(text):
        c = text[i]
        if in_str:
            cur.append(c)
            if c == "\\" and i + 1 < len(text):
                cur.append(text[i + 1])
                i += 2
                continue
            if c == '"':
                in_str = False
        else:
            if c == '"':
                in_str = True
                cur.append(c)
            elif c == "(":
                depth_paren += 1
                cur.append(c)
            elif c == ")":
                depth_paren -= 1
                cur.append(c)
            elif c == "{":
                depth_brace += 1
                cur.append(c)
            elif c == "}":
                depth_brace -= 1
                cur.append(c)
            elif c == sep and depth_paren == 0 and depth_brace == 0:
                item = "".join(cur).strip()
                if item:
                    parts.append(item)
                cur = []
                i += 1
                continue
            else:
                cur.append(c)
        i += 1
    tail = "".join(cur).strip()
    if tail:
        parts.append(tail)
    return parts


def extract_map_body(src: str, map_name: str) -> str:
    m = re.search(rf"\b{re.escape(map_name)}\s*=\s*\{{", src)
    if not m:
        raise ValueError(f"Could not locate {map_name}")
    start = m.end()
    depth = 1
    in_str = False
    i = start
    while i < len(src) and depth > 0:
        c = src[i]
        if in_str:
            if c == "\\" and i + 1 < len(src):
                i += 2
                continue
            if c == '"':
                in_str = False
        else:
            if c == '"':
                in_str = True
            elif c == "{":
                depth += 1
            elif c == "}":
                depth -= 1
                if depth == 0:
                    return src[start:i]
        i += 1
    raise ValueError(f"Unterminated {map_name}")


def strip_pp_lines(text: str) -> str:
    return "\n".join(line for line in text.splitlines() if not line.lstrip().startswith("#"))


def eval_c_expr(expr: str) -> int:
    s = expr.strip()
    if not s:
        return 0
    if s == "CABLE_DEFAULT":
        return 0
    if s == "SPI_FLASH":
        return 0
    if s == "BPI_FLASH":
        return 1
    m_mhz = re.fullmatch(r"CABLE_MHZ\s*\((.+)\)", s)
    if m_mhz:
        return eval_c_expr(m_mhz.group(1)) * 1_000_000

    env = {
        "FT232RL_TXD": 0, "FT232RL_RXD": 1, "FT232RL_RTS": 2, "FT232RL_CTS": 3,
        "FT232RL_DTR": 4, "FT232RL_DSR": 5, "FT232RL_DCD": 6, "FT232RL_RI": 7,
        "FTDI_INTF_A": 1, "FTDI_INTF_B": 2, "FTDI_INTF_C": 3, "FTDI_INTF_D": 4,
        "COMM_JTAG": 1, "COMM_SPI": 2, "COMM_DFU": 4,
        "SPI_FLASH": 0, "BPI_FLASH": 1,
        "CABLE_DEFAULT": 0,
        "STATR": 0, "FUNCR": 1, "CONFR": 2, "NVCONFR": 3, "NONER": 99,
    }
    for k in range(8):
        env[f"DBUS{k}"] = 1 << k
        env[f"CBUS{k}"] = 1 << (8 + k)
    return int(eval(s, {"__builtins__": {}}, env))


def unquote(s: str) -> str:
    s = s.strip()
    if len(s) >= 2 and s[0] == '"' and s[-1] == '"':
        return bytes(s[1:-1], "utf-8").decode("unicode_escape")
    return s


# ---------------------------------------------------------------------------
# Parse cable.hpp
# ---------------------------------------------------------------------------

COMM_TYPE_MAP = {
    "MODE_ANLOGICCABLE": ("anlogic-cable", True, False, False, 6_000_000, 12_000_000),
    "MODE_CH552_JTAG": ("ch552", True, False, False, 2_000_000, 6_000_000),
    "MODE_FTDI_BITBANG": ("ftdi-bitbang", True, True, False, 100_000, 1_000_000),
    "MODE_FTDI_SERIAL": ("ftdi-mpsse", True, True, False, 6_000_000, 30_000_000),
    "MODE_JLINK": ("jlink", True, False, False, 4_000_000, 50_000_000),
    "MODE_DIRTYJTAG": ("dirty-jtag", True, False, False, 6_000_000, 24_000_000),
    "MODE_USBBLASTER": ("usb-blaster", True, False, False, 6_000_000, 24_000_000),
    "MODE_CMSISDAP": ("cmsis-dap", True, False, False, 5_000_000, 20_000_000),
    "MODE_DFU": ("usb-dfu", False, False, True, 12_000_000, 12_000_000),
    "MODE_XVC_CLIENT": ("xvc", True, False, False, 10_000_000, 50_000_000),
    "MODE_LIBGPIOD_BITBANG": ("libgpiod", True, True, False, 500_000, 5_000_000),
    "MODE_JETSONNANO_BITBANG": ("jetson-nano", True, False, False, 500_000, 5_000_000),
    "MODE_REMOTEBITBANG": ("remote-bitbang", True, False, False, 1_000_000, 10_000_000),
    "MODE_CH347": ("ch347", True, True, False, 15_000_000, 60_000_000),
    "MODE_GWU2X": ("gwu2x", True, False, False, 6_000_000, 12_000_000),
    "MODE_ESP": ("esp-usb-jtag", True, False, False, 10_000_000, 40_000_000),
    "MODE_XPCU": ("xpcu", True, False, False, 6_000_000, 24_000_000),
    "MODE_DIGILENT_ADEPT": ("digilent-adept", True, False, False, 6_000_000, 30_000_000),
}

INTF_NAMES = {1: "A", 2: "B", 3: "C", 4: "D"}


def parse_cables(src: str) -> list[dict]:
    clean = strip_pp_lines(strip_c_comments(src))
    body = extract_map_body(clean, "cable_list")
    entries = split_top_level(body)
    out: dict[str, dict] = {}

    for entry in entries:
        assert entry.startswith("{") and entry.endswith("}"), f"Unexpected cable entry: {entry}"
        inner = entry[1:-1].strip()
        kv = split_top_level(inner)
        if len(kv) != 2:
            raise ValueError(f"Expected 2 elements in cable entry: {entry}")
        cid = unquote(kv[0])
        val = kv[1].strip()

        def make_entry(mode_name: str, vid: int, pid: int, intf: int | None,
                       blv: int | None = None, bld: int | None = None,
                       bhv: int | None = None, bhd: int | None = None) -> dict:
            driver, jtag, spi, dfu, def_clk, max_clk = COMM_TYPE_MAP[mode_name]
            return {
                "id": cid,
                "displayName": cid,
                "driverKind": driver,
                "vendorId": f"0x{vid:04X}" if vid else None,
                "productId": f"0x{pid:04X}" if pid else None,
                "defaultInterface": INTF_NAMES.get(intf) if intf else None,
                "defaultClockHz": def_clk,
                "maxClockHz": max_clk,
                "supportsJtag": jtag,
                "supportsSpi": spi,
                "supportsDfu": dfu,
                "defaultPins": None,
                "qualification": "ModelVerified" if driver in ("ftdi-mpsse", "ch347", "cmsis-dap", "dirty-jtag", "usb-dfu") else (
                    "Simulated" if driver in ("xvc", "remote-bitbang") else "Experimental"
                ),
                "mpsseLowVal": f"0x{blv:02X}" if blv is not None else None,
                "mpsseLowDir": f"0x{bld:02X}" if bld is not None else None,
                "mpsseHighVal": f"0x{bhv:02X}" if bhv is not None else None,
                "mpsseHighDir": f"0x{bhd:02X}" if bhd is not None else None,
            }

        m = re.fullmatch(r"(FTDI_SER|FTDI_BB)\s*\((.+)\)", val, re.S)
        if m:
            args = split_top_level(m.group(2))
            mode = "MODE_FTDI_SERIAL" if m.group(1) == "FTDI_SER" else "MODE_FTDI_BITBANG"
            out[cid] = make_entry(
                mode, eval_c_expr(args[0]), eval_c_expr(args[1]), eval_c_expr(args[2]),
                eval_c_expr(args[3]), eval_c_expr(args[4]), eval_c_expr(args[5]), eval_c_expr(args[6])
            )
            continue

        m = re.fullmatch(r"CMSIS_CL\s*\((.+)\)", val, re.S)
        if m:
            args = split_top_level(m.group(1))
            out[cid] = make_entry("MODE_CMSISDAP", eval_c_expr(args[0]), eval_c_expr(args[1]), None)
            continue

        m = re.fullmatch(r"CABLE_DEF\s*\((.+)\)", val, re.S)
        if m:
            args = split_top_level(m.group(1))
            out[cid] = make_entry(args[0].strip(), eval_c_expr(args[1]), eval_c_expr(args[2]), None)
            continue

        m = re.fullmatch(r"CABLE_DEF_FULL\s*\((.+)\)", val, re.S)
        if m:
            args = split_top_level(m.group(1))
            out[cid] = make_entry(
                args[0].strip(), eval_c_expr(args[1]), eval_c_expr(args[2]), None,
                eval_c_expr(args[3]), eval_c_expr(args[4]), eval_c_expr(args[5]), eval_c_expr(args[6])
            )
            continue

        if val.startswith("{") and val.endswith("}"):
            args = split_top_level(val[1:-1])
            out[cid] = make_entry(args[0].strip(), 0, 0, None)
            continue

        raise ValueError(f"Unrecognized cable definition for {cid}: {val}")

    # Preserve FPGALoader native/virtual aliases so existing configs & tests never break
    native_aliases = [
        {"id": "ft4232h", "displayName": "FTDI FT4232H MPSSE", "driverKind": "ftdi-mpsse", "vendorId": "0x0403", "productId": "0x6011", "defaultInterface": "A", "defaultClockHz": 6000000, "maxClockHz": 30000000, "supportsJtag": True, "supportsSpi": True, "supportsDfu": False, "defaultPins": None, "qualification": "ModelVerified", "mpsseLowVal": "0x08", "mpsseLowDir": "0x0B", "mpsseHighVal": None, "mpsseHighDir": None},
        {"id": "ft232h", "displayName": "FTDI FT232H MPSSE", "driverKind": "ftdi-mpsse", "vendorId": "0x0403", "productId": "0x6014", "defaultInterface": "A", "defaultClockHz": 6000000, "maxClockHz": 30000000, "supportsJtag": True, "supportsSpi": True, "supportsDfu": False, "defaultPins": None, "qualification": "ModelVerified", "mpsseLowVal": "0x08", "mpsseLowDir": "0x0B", "mpsseHighVal": None, "mpsseHighDir": None},
        {"id": "ft232r", "displayName": "FTDI FT232R Bitbang", "driverKind": "ftdi-bitbang", "vendorId": "0x0403", "productId": "0x6001", "defaultInterface": "A", "defaultClockHz": 100000, "maxClockHz": 1000000, "supportsJtag": True, "supportsSpi": True, "supportsDfu": False, "defaultPins": "TDI:TDO:TCK:TMS", "qualification": "Experimental", "mpsseLowVal": None, "mpsseLowDir": None, "mpsseHighVal": None, "mpsseHighDir": None},
        {"id": "busblaster", "displayName": "Dangerous Prototypes Bus Blaster", "driverKind": "ftdi-mpsse", "vendorId": "0x0403", "productId": "0x6010", "defaultInterface": "A", "defaultClockHz": 6000000, "maxClockHz": 30000000, "supportsJtag": True, "supportsSpi": False, "supportsDfu": False, "defaultPins": None, "qualification": "Experimental", "mpsseLowVal": "0x08", "mpsseLowDir": "0x1B", "mpsseHighVal": "0x08", "mpsseHighDir": "0x0B"},
        {"id": "ch347", "displayName": "WCH CH347 High-Speed USB JTAG/SPI", "driverKind": "ch347", "vendorId": "0x1A86", "productId": "0x55DD", "defaultInterface": None, "defaultClockHz": 15000000, "maxClockHz": 60000000, "supportsJtag": True, "supportsSpi": True, "supportsDfu": False, "defaultPins": None, "qualification": "ModelVerified", "mpsseLowVal": None, "mpsseLowDir": None, "mpsseHighVal": None, "mpsseHighDir": None},
        {"id": "xpc", "displayName": "Xilinx Platform Cable USB", "driverKind": "xpcu", "vendorId": "0x03FD", "productId": "0x0008", "defaultInterface": None, "defaultClockHz": 6000000, "maxClockHz": 24000000, "supportsJtag": True, "supportsSpi": False, "supportsDfu": False, "defaultPins": None, "qualification": "Experimental", "mpsseLowVal": None, "mpsseLowDir": None, "mpsseHighVal": None, "mpsseHighDir": None},
        {"id": "esp_usb_jtag", "displayName": "Espressif ESP32 USB-JTAG", "driverKind": "esp-usb-jtag", "vendorId": "0x303A", "productId": "0x1001", "defaultInterface": None, "defaultClockHz": 10000000, "maxClockHz": 40000000, "supportsJtag": True, "supportsSpi": False, "supportsDfu": False, "defaultPins": None, "qualification": "Experimental", "mpsseLowVal": None, "mpsseLowDir": None, "mpsseHighVal": None, "mpsseHighDir": None},
        {"id": "slogic", "displayName": "Sipeed SLogic Combo 8", "driverKind": "slogic", "vendorId": "0xD6E7", "productId": "0x3507", "defaultInterface": None, "defaultClockHz": 6000000, "maxClockHz": 24000000, "supportsJtag": True, "supportsSpi": True, "supportsDfu": False, "defaultPins": None, "qualification": "Experimental", "mpsseLowVal": None, "mpsseLowDir": None, "mpsseHighVal": None, "mpsseHighDir": None},
        {"id": "spidev", "displayName": "Linux spidev Direct SPI", "driverKind": "spidev", "vendorId": None, "productId": None, "defaultInterface": None, "defaultClockHz": 10000000, "maxClockHz": 50000000, "supportsJtag": False, "supportsSpi": True, "supportsDfu": False, "defaultPins": None, "qualification": "Experimental", "mpsseLowVal": None, "mpsseLowDir": None, "mpsseHighVal": None, "mpsseHighDir": None},
        {"id": "ftdi-legacy", "displayName": "Optional libftdi MPSSE Backend", "driverKind": "ftdi-legacy", "vendorId": "0x0403", "productId": "0x6010", "defaultInterface": "A", "defaultClockHz": 6000000, "maxClockHz": 30000000, "supportsJtag": True, "supportsSpi": False, "supportsDfu": False, "defaultPins": None, "qualification": "ModelVerified", "mpsseLowVal": None, "mpsseLowDir": None, "mpsseHighVal": None, "mpsseHighDir": None},
        {"id": "simulated", "displayName": "Behavioral Simulated Adapter", "driverKind": "simulated", "vendorId": None, "productId": None, "defaultInterface": None, "defaultClockHz": 10000000, "maxClockHz": 50000000, "supportsJtag": True, "supportsSpi": True, "supportsDfu": True, "defaultPins": None, "qualification": "Simulated", "mpsseLowVal": None, "mpsseLowDir": None, "mpsseHighVal": None, "mpsseHighDir": None},
    ]
    for alias in native_aliases:
        out.setdefault(alias["id"], alias)

    return [out[k] for k in sorted(out, key=str.lower)]


# ---------------------------------------------------------------------------
# Parse part.hpp
# ---------------------------------------------------------------------------

def normalize_family_and_caps(mfg: str, fam: str, model: str) -> tuple[str, list[str], str | None, str]:
    m = mfg.lower()
    f = fam.lower()
    mod = model.lower()
    if "gowin" in m:
        return "gowin", ["SramLoad", "ExternalSpiFlash", "InternalFlash", "UserFlash", "ReadRegister", "Reset"], None, (
            "Simulated" if mod == "gw2a(r)-18(c)" else "Experimental"
        )
    if "xilinx" in m:
        if "xcf" in f:
            return "xilinx-xcf", ["InternalFlash", "Reset"], None, "Experimental"
        if "xc2c" in f or "xc95" in f:
            return "xilinx-cpld", ["InternalFlash", "Reset"], None, "Experimental"
        if "spartan3" in f:
            return "xilinx-3", ["SramLoad", "ExternalSpiFlash", "Reset"], None, "Experimental"
        if "spartan6" in f:
            return "xilinx-6", ["SramLoad", "ExternalSpiFlash", "ReadDna", "ReadRegister", "Reset"], f"spiOverJtag_{mod}.bit.gz", "Experimental"
        if "zynqmp" in f or "ultrascale" in f or "kria" in f:
            return "xilinx-usp", ["SramLoad", "ReadDna", "ReadRegister", "Reset"], None, "Experimental"
        qual = "Simulated" if mod in ("xc7a35t", "xc7a100t") else "Experimental"
        return "xilinx-7", ["SramLoad", "ExternalSpiFlash", "BpiFlash", "ReadDna", "ReadRegister", "OtpFuse", "Reset"], f"spiOverJtag_{mod}.bit.gz", qual
    if "lattice" in m:
        if "machxo" in f:
            return "lattice-machxo", ["SramLoad", "InternalFlash", "UserFlash", "Reset"], None, "Experimental"
        if "nexus" in f or "crosslink" in f or "certus" in f:
            return "lattice-nexus", ["SramLoad", "ExternalSpiFlash", "Reset"], None, "Experimental"
        return "lattice-ecp5", ["SramLoad", "ExternalSpiFlash", "ReadRegister", "Reset"], None, "Experimental"
    if "altera" in m or "intel" in m:
        if "max 10" in f or "max10" in f:
            return "altera-max10", ["SramLoad", "InternalFlash", "UserFlash", "Reset"], None, "Experimental"
        if "agilex" in f:
            return "altera-agilex", ["SramLoad", "Reset"], None, "Experimental"
        return "altera", ["SramLoad", "ExternalSpiFlash", "Reset"], None, "Experimental"
    if "efinix" in m:
        return "efinix", ["SramLoad", "DirectSpiFlash", "ExternalSpiFlash", "Reset"], None, "Experimental"
    if "anlogic" in m:
        return "anlogic", ["SramLoad", "ExternalSpiFlash", "Reset"], None, "Experimental"
    if "cologne" in m:
        return "cologne-chip", ["SramLoad", "DirectSpiFlash", "ExternalSpiFlash", "Reset"], None, "Experimental"
    return m, ["SramLoad", "Reset"], None, "Experimental"


CANONICAL_IDCODE_ALIASES = {
    0x0000081B: "gw2a-18c",
    0x0100581B: "gw1n-9",
    0x0001281B: "gw5a-25",
    0x0362D093: "xc7a35t",
    0x03631093: "xc7a100t",
    0x04724093: "xck26",
    0x04001093: "xc6slx9",
    0x09604093: "xc9572xl",
    0x05046093: "xcf04s",
    0x41113043: "lfe5u-85f",
    0x012BD043: "lcmxo2-7000he",
    0x010F4043: "lfcpnx-100",
    0x020F30DD: "ep4ce22",
    0x02D020DD: "5cseba6",
    0x031050DD: "10m50da",
    0x20000001: "ccgm1a1",
}


def parse_parts(src: str) -> list[dict]:
    clean = strip_pp_lines(strip_c_comments(src))
    body = extract_map_body(clean, "fpga_list")
    entries = split_top_level(body)
    by_id: dict[str, dict] = {}
    used_ids: set[str] = set()

    for entry in entries:
        assert entry.startswith("{") and entry.endswith("}"), f"Unexpected part entry: {entry}"
        kv = split_top_level(entry[1:-1])
        idcode = eval_c_expr(kv[0])
        fields = split_top_level(kv[1].strip()[1:-1])
        mfg = unquote(fields[0])
        fam = unquote(fields[1])
        model = unquote(fields[2])
        ir_len = eval_c_expr(fields[3])

        norm_fam, caps, bridge, qual = normalize_family_and_caps(mfg, fam, model)
        # Keep top nibble masked when upstream stored version=0, else exact 32-bit mask
        id_mask = "0x0FFFFFFF" if (idcode & 0xF000_0000) == 0 else "0xFFFFFFFF"

        base_id = CANONICAL_IDCODE_ALIASES.get(idcode) or re.sub(r"[^a-zA-Z0-9._-]+", "-", model.lower()).strip("-")
        pid = base_id
        if pid in used_ids:
            pid = f"{base_id}-{idcode:08x}"
        used_ids.add(pid)

        by_id[pid] = {
            "id": pid,
            "displayName": f"{mfg} {fam} {model}".strip(),
            "family": norm_fam,
            "idCode": f"0x{idcode:08X}",
            "idCodeMask": id_mask,
            "irWidth": ir_len,
            "capabilities": caps,
            "defaultBridgeName": bridge,
            "qualification": qual,
            "manufacturer": mfg,
            "model": model,
        }

    # Add non-JTAG-IDCODE parts needed by direct SPI / DFU boards
    extra_parts = [
        {"id": "ice40up5k", "displayName": "Lattice iCE40UP5K", "family": "lattice-ice40", "idCode": "0x00000000", "idCodeMask": "0x00000000", "irWidth": 8, "capabilities": ["DirectSpiFlash", "SramLoad", "OtpFuse", "Reset"], "defaultBridgeName": None, "qualification": "Experimental", "manufacturer": "lattice", "model": "ice40up5k"},
        {"id": "agfb014", "displayName": "Intel/Altera Agilex 7 AGFB014", "family": "altera-agilex", "idCode": "0x0341A0DD", "idCodeMask": "0xFFFFFFFF", "irWidth": 10, "capabilities": ["SramLoad", "Reset"], "defaultBridgeName": None, "qualification": "Experimental", "manufacturer": "altera", "model": "agfb014"},
        {"id": "t20", "displayName": "Efinix Trion T20", "family": "efinix", "idCode": "0x00220A79", "idCodeMask": "0x0FFFFFFF", "irWidth": 4, "capabilities": ["SramLoad", "DirectSpiFlash", "ExternalSpiFlash", "Reset"], "defaultBridgeName": None, "qualification": "Experimental", "manufacturer": "efinix", "model": "t20"},
        {"id": "ti60", "displayName": "Efinix Titanium Ti60", "family": "efinix", "idCode": "0x00620A79", "idCodeMask": "0x0FFFFFFF", "irWidth": 5, "capabilities": ["SramLoad", "DirectSpiFlash", "ExternalSpiFlash", "Reset"], "defaultBridgeName": None, "qualification": "Experimental", "manufacturer": "efinix", "model": "ti60"},
        {"id": "eg4s20", "displayName": "Anlogic EG4S20", "family": "anlogic", "idCode": "0x00200C35", "idCodeMask": "0x0FFFFFFF", "irWidth": 8, "capabilities": ["SramLoad", "ExternalSpiFlash", "Reset"], "defaultBridgeName": None, "qualification": "Experimental", "manufacturer": "anlogic", "model": "eg4s20"},
        {"id": "eos-s3", "displayName": "QuickLogic EOS-S3", "family": "quicklogic", "idCode": "0x00000000", "idCodeMask": "0x00000000", "irWidth": 4, "capabilities": ["Dfu", "DirectSpiFlash", "Reset"], "defaultBridgeName": None, "qualification": "Experimental", "manufacturer": "quicklogic", "model": "eos-s3"},
    ]
    for p in extra_parts:
        by_id.setdefault(p["id"], p)

    return [by_id[k] for k in sorted(by_id, key=str.lower)]


# ---------------------------------------------------------------------------
# Parse board.hpp
# ---------------------------------------------------------------------------

def resolve_part_id(pkg: str, parts: list[dict]) -> str | None:
    if not pkg:
        return None
    low = pkg.lower()
    # Direct ID match
    for p in parts:
        if p["id"].lower() == low:
            return p["id"]
    # Best prefix match against model or id
    best: str | None = None
    best_len = 0
    for p in parts:
        candidates = [p["id"].lower()]
        if p.get("model"):
            candidates.append(p["model"].lower())
        for c in candidates:
            if len(c) >= 3 and len(c) > best_len and low.startswith(c):
                best = p["id"]
                best_len = len(c)
    return best


def parse_boards(src: str, parts: list[dict], cables: list[dict]) -> list[dict]:
    clean = strip_pp_lines(strip_c_comments(src))
    body = extract_map_body(clean, "board_list")
    entries = split_top_level(body)
    cable_ids = {c["id"].lower(): c["id"] for c in cables}
    out: dict[str, dict] = {}

    for entry in entries:
        bid: str
        fpga_part = ""
        cable_name = ""
        mfg = ""
        mode = "jtag"
        flash_type = "spi"
        rst = 0
        done = 0
        oe = 0
        freq = 0
        dfu_vid = None
        dfu_pid = None
        dfu_alt = None

        m_jtag = re.fullmatch(r"JTAG_BOARD\s*\((.+)\)", entry, re.S)
        m_jbb = re.fullmatch(r"JTAG_BITBANG_BOARD\s*\((.+)\)", entry, re.S)
        m_spi = re.fullmatch(r"SPI_BOARD\s*\((.+)\)", entry, re.S)
        m_dfu = re.fullmatch(r"DFU_BOARD\s*\((.+)\)", entry, re.S)

        if m_jtag:
            a = split_top_level(m_jtag.group(1))
            bid = unquote(a[0])
            fpga_part = unquote(a[1])
            cable_name = unquote(a[2])
            flash_type = "bpi" if eval_c_expr(a[3]) == 1 else "spi"
            rst = eval_c_expr(a[4])
            done = eval_c_expr(a[5])
            freq = eval_c_expr(a[6])
        elif m_jbb:
            a = split_top_level(m_jbb.group(1))
            bid = unquote(a[0])
            fpga_part = unquote(a[1])
            cable_name = unquote(a[2])
            flash_type = "bpi" if eval_c_expr(a[3]) == 1 else "spi"
            rst = eval_c_expr(a[4])
            done = eval_c_expr(a[5])
            freq = eval_c_expr(a[10])
        elif m_spi:
            a = split_top_level(m_spi.group(1))
            bid = unquote(a[0])
            mfg = unquote(a[1])
            fpga_part = unquote(a[2])
            cable_name = unquote(a[3])
            rst = eval_c_expr(a[4])
            done = eval_c_expr(a[5])
            oe = eval_c_expr(a[6])
            freq = eval_c_expr(a[13])
            mode = "spi"
        elif m_dfu:
            a = split_top_level(m_dfu.group(1))
            bid = unquote(a[0])
            fpga_part = unquote(a[1])
            cable_name = unquote(a[2])
            dfu_vid = f"0x{eval_c_expr(a[3]):04X}"
            dfu_pid = f"0x{eval_c_expr(a[4]):04X}"
            dfu_alt = eval_c_expr(a[5])
            mode = "dfu"
        elif entry.startswith("{") and entry.endswith("}"):
            kv = split_top_level(entry[1:-1])
            bid = unquote(kv[0])
            fields = split_top_level(kv[1].strip()[1:-1])
            mfg = unquote(fields[0])
            cable_name = unquote(fields[1])
            fpga_part = unquote(fields[2])
            rst = eval_c_expr(fields[3])
            done = eval_c_expr(fields[4])
            oe = eval_c_expr(fields[5])
            comm_val = eval_c_expr(fields[6])
            mode = "dfu" if (comm_val & 4) else ("spi" if (comm_val & 2) else "jtag")
            flash_type = "bpi" if eval_c_expr(fields[7]) == 1 else "spi"
            freq = eval_c_expr(fields[10])
        else:
            raise ValueError(f"Unrecognized board entry: {entry}")

        canon_cable = cable_ids.get(cable_name.lower()) if cable_name else None
        if cable_name and canon_cable is None:
            raise ValueError(f"Board '{bid}' references unknown cable '{cable_name}'")

        part_id = resolve_part_id(fpga_part, parts)
        if bid == "tangprimer20k" and part_id is None:
            part_id = "gw2a-18c"
        elif bid == "tangnano9k" and part_id is None:
            part_id = "gw1n-9"
        elif bid == "tangnano20k" and part_id is None:
            part_id = "gw2a-18c"
        elif bid == "tangprimer25k" and part_id is None:
            part_id = "gw5a-25"

        flash_mode = "dfu" if mode == "dfu" else ("direct-spi" if mode == "spi" else ("jtag-bpi" if flash_type == "bpi" else "jtag-spi"))
        qual = "Simulated" if bid in ("tangprimer20k", "arty_a7_35t") else "Experimental"
        display = f"{bid} ({fpga_part})" if fpga_part else bid

        out[bid] = {
            "id": bid,
            "displayName": display,
            "partId": part_id,
            "cableId": canon_cable,
            "cableInterface": None,
            "defaultClockHz": freq if freq > 0 else None,
            "flashMode": flash_mode,
            "hasExternalFlash": True,
            "qualification": qual,
            "fpgaPartPackage": fpga_part or None,
            "manufacturer": mfg or None,
            "mode": mode,
            "flashType": flash_type,
            "resetPin": rst,
            "donePin": done,
            "oePin": oe,
            "dfuVid": dfu_vid,
            "dfuPid": dfu_pid,
            "dfuAltSetting": dfu_alt,
        }

    # Ensure FPGALoader test & bench boards exist
    extra_boards = [
        {"id": "arty_a7_35t", "displayName": "Digilent Arty A7-35T", "partId": "xc7a35t", "cableId": "digilent", "cableInterface": "A", "defaultClockHz": 10000000, "flashMode": "jtag-spi", "hasExternalFlash": True, "qualification": "Simulated", "fpgaPartPackage": "xc7a35ticsg324", "manufacturer": "digilent", "mode": "jtag", "flashType": "spi", "resetPin": 0, "donePin": 0, "oePin": 0, "dfuVid": None, "dfuPid": None, "dfuAltSetting": None},
        {"id": "arty_a7_100t", "displayName": "Digilent Arty A7-100T", "partId": "xc7a100t", "cableId": "digilent", "cableInterface": "A", "defaultClockHz": 10000000, "flashMode": "jtag-spi", "hasExternalFlash": True, "qualification": "Experimental", "fpgaPartPackage": "xc7a100tcsg324", "manufacturer": "digilent", "mode": "jtag", "flashType": "spi", "resetPin": 0, "donePin": 0, "oePin": 0, "dfuVid": None, "dfuPid": None, "dfuAltSetting": None},
        {"id": "kria_k26", "displayName": "AMD Kria K26 SOM", "partId": "xck26", "cableId": "ft4232h", "cableInterface": "A", "defaultClockHz": 15000000, "flashMode": "none", "hasExternalFlash": False, "qualification": "Experimental", "fpgaPartPackage": "xck26", "manufacturer": "xilinx", "mode": "jtag", "flashType": "spi", "resetPin": 0, "donePin": 0, "oePin": 0, "dfuVid": None, "dfuPid": None, "dfuAltSetting": None},
        {"id": "simulated_dev", "displayName": "Simulated Tang Primer 20K Bench", "partId": "gw2a-18c", "cableId": "simulated", "cableInterface": None, "defaultClockHz": 10000000, "flashMode": "jtag-spi", "hasExternalFlash": True, "qualification": "Simulated", "fpgaPartPackage": "gw2a-18c", "manufacturer": "simulated", "mode": "jtag", "flashType": "spi", "resetPin": 0, "donePin": 0, "oePin": 0, "dfuVid": None, "dfuPid": None, "dfuAltSetting": None},
    ]
    for b in extra_boards:
        out.setdefault(b["id"], b)

    return [out[k] for k in sorted(out, key=str.lower)]


# ---------------------------------------------------------------------------
# Parse spiFlashdb.hpp
# ---------------------------------------------------------------------------

def parse_flash_db(src: str) -> list[dict]:
    clean = strip_pp_lines(strip_c_comments(src))
    body = extract_map_body(clean, "flash_list")
    entries = split_top_level(body)
    quirks: list[dict] = []

    for entry in entries:
        kv = split_top_level(entry[1:-1])
        jedec = eval_c_expr(kv[0])
        mfg = (jedec >> 16) & 0xFF
        type_cap = jedec & 0xFFFF

        fields_txt = kv[1].strip()[1:-1]
        props: dict[str, str] = {}
        for item in split_top_level(fields_txt):
            m = re.match(r"\.([a-zA-Z0-9_]+)\s*=\s*(.+)$", item.strip(), re.S)
            if m:
                props[m.group(1)] = m.group(2).strip()

        vendor = unquote(props.get("manufacturer", f"JEDEC 0x{mfg:02X}"))
        model = unquote(props.get("model", f"0x{type_cap:04X}"))
        nr_sector = eval_c_expr(props.get("nr_sector", "64"))
        size_bytes = nr_sector * 65536
        subsector = props.get("subsector_erase", "true").lower() == "true"
        global_lock = props.get("global_lock", "false").lower() == "true"
        quad_reg = eval_c_expr(props.get("quad_register", "NONER"))
        quad_mode = 0 if quad_reg == 99 else (1 if quad_reg == 0 else 2)

        quirks.append({
            "manufacturerId": f"0x{mfg:02X}",
            "memoryTypeAndCapacity": f"0x{type_cap:04X}",
            "vendorName": vendor,
            "modelName": model,
            "overrideSizeBytes": size_bytes,
            "pageSizeBytes": 256,
            "sectorSizeBytes": 4096 if subsector else 65536,
            "requiresGlobalBlockUnlock": global_lock,
            "supports4ByteAddressing": size_bytes > 16 * 1024 * 1024,
            "quadEnableMode": quad_mode,
        })

    # Ensure SST26VF016B (0xBF2641) is present alongside upstream SST26VF032B/064B
    if not any(q["manufacturerId"] == "0xBF" and q["memoryTypeAndCapacity"] == "0x2641" for q in quirks):
        quirks.append({
            "manufacturerId": "0xBF",
            "memoryTypeAndCapacity": "0x2641",
            "vendorName": "microchip",
            "modelName": "SST26VF016B",
            "overrideSizeBytes": 2097152,
            "pageSizeBytes": 256,
            "sectorSizeBytes": 4096,
            "requiresGlobalBlockUnlock": True,
            "supports4ByteAddressing": False,
            "quadEnableMode": 0,
        })

    # Add manufacturer-level wildcards for SFDP chips not explicitly listed
    for mfg, vname, qe in [
        ("0xEF", "Winbond", 2),
        ("0xC2", "Macronix", 1),
        ("0x20", "Micron/ST", 0),
        ("0x9D", "ISSI", 1),
        ("0xC8", "GigaDevice", 2),
        ("0x01", "Infineon/Cypress", 2),
        ("0x85", "Puya", 2),
    ]:
        quirks.append({
            "manufacturerId": mfg,
            "memoryTypeAndCapacity": None,
            "vendorName": vname,
            "modelName": None,
            "overrideSizeBytes": None,
            "pageSizeBytes": 256,
            "sectorSizeBytes": 4096,
            "requiresGlobalBlockUnlock": False,
            "supports4ByteAddressing": True,
            "quadEnableMode": qe,
        })

    return quirks


def main() -> int:
    local_dir = Path(sys.argv[1]) if len(sys.argv) > 1 else None
    repo_root = Path(__file__).resolve().parent.parent
    catalog_dir = repo_root / "catalog"
    catalog_dir.mkdir(parents=True, exist_ok=True)

    cables = parse_cables(fetch_or_read("cable.hpp", local_dir))
    parts = parse_parts(fetch_or_read("part.hpp", local_dir))
    boards = parse_boards(fetch_or_read("board.hpp", local_dir), parts, cables)
    quirks = parse_flash_db(fetch_or_read("spiFlashdb.hpp", local_dir))

    (catalog_dir / "cables.json").write_text(json.dumps(cables, indent=2) + "\n", encoding="utf-8")
    (catalog_dir / "parts.json").write_text(json.dumps(parts, indent=2) + "\n", encoding="utf-8")
    (catalog_dir / "boards.json").write_text(json.dumps(boards, indent=2) + "\n", encoding="utf-8")
    (catalog_dir / "flash-quirks.json").write_text(json.dumps(quirks, indent=2) + "\n", encoding="utf-8")

    print(f"Imported {len(cables)} cables, {len(parts)} parts, {len(boards)} boards, {len(quirks)} flash quirks.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
