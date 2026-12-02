"""Resolve a local AIR listener and its default model without invoking inference."""
import json
import os
from pathlib import Path
import re
import tomllib
import urllib.request

import air_provider


DEFAULT_OUTPUT_CEILING = 32768


def positive_tokens(value):
    return type(value) in (int, float) and 0 < value <= 2**53 - 1 and value == int(value)


def read_wire_capabilities():
    override = os.environ.get("PI_AIR_WIRE_CAPABILITIES_FILE")
    path = Path(override) if override is not None else Path.home() / "arboreal/inference-router/pi-wire-capabilities.json"
    try:
        with path.open(encoding="utf-8") as stream:
            data = json.load(stream)
    except FileNotFoundError:
        if override is not None:
            raise
        return {}
    if not isinstance(data, dict) or not isinstance(data.get("engines"), dict):
        raise ValueError("Invalid Pi wire capabilities file")
    for engine in data["engines"].values():
        if not isinstance(engine, dict) or engine.get("dialect") not in ("openai", "llama", "hyper"):
            raise ValueError("Invalid Pi engine wire dialect")
        models = engine.get("models")
        if models is None:
            continue
        if not isinstance(models, dict) or any(
            not isinstance(offer, dict) or not positive_tokens(offer.get("maxOutputTokens", DEFAULT_OUTPUT_CEILING))
            for offer in models.values()
        ):
            raise ValueError("Invalid Pi model wire capabilities")
    return data["engines"]


def context_window(placements, status):
    defaults = [next((profile["MaxContext"] for profile in row["Profiles"]
                      if profile["Name"] == row.get("DefaultProfile")), row.get("ConfiguredContextWindow"))
                for _, row in placements]
    if all(positive_tokens(window) for window in defaults):
        return int(min(defaults))
    live = {entry["Engine"]: entry for entry in status if entry["Healthy"] and not entry.get("SwitchingToward")}
    observed = []
    for engine, row in placements:
        window = row.get("ObservedContextWindow")
        if positive_tokens(window):
            observed.append(window)
        elif engine in live and row["Id"] in live[engine]["LoadedModels"]:
            entry = live[engine]
            window = (entry.get("ObservedModelWindows") or {}).get(row["Id"])
            if window is None and len(entry["LoadedModels"]) == 1:
                window = entry.get("ActiveContextWindow")
            observed.append(window)
    return int(min(observed)) if observed and all(positive_tokens(window) for window in observed) else 4096


def router_provider(path):
    with open(path, "rb") as stream:
        config = json.load(stream) if str(path).lower().endswith(".json") else tomllib.load(stream)
    origin = config["listen"].rstrip("/")
    if not re.fullmatch(r"http://127\.0\.0\.1:[1-9][0-9]{0,4}", origin):
        raise ValueError("The Pi AIR launcher requires a loopback listener")
    capabilities = read_wire_capabilities()
    key = os.environ.get("AIR_API_KEY")
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), air_provider.RefuseRedirect())
    def snapshot(surface):
        request = urllib.request.Request(origin + "/admin/" + surface,
                                     headers={"Authorization": "Bearer " + key} if key else {})
        with opener.open(request, timeout=10) as response:
            return air_provider.read_json(response, 4 * 1024 * 1024)

    catalog = snapshot("catalog")
    rows = [(engine["Name"], model) for engine in catalog["Engines"] for model in engine["Models"]]
    if not rows:
        raise ValueError("AIR has no configured models")
    default = catalog.get("DefaultModel")
    model = next((row for _, row in rows if row["Id"] == default or default in row["Aliases"]), rows[0][1])
    try:
        status = snapshot("status")["Engines"]
        resident = {name for engine in status if engine["Healthy"] for name in engine["LoadedModels"]}
    except (OSError, KeyError, ValueError):
        status = []
        resident = set()
    if model["Id"] not in resident:
        model = next((row for _, row in rows if row["Id"] in resident), model)
    model_id = model["Id"]
    window = context_window([(engine, row) for engine, row in rows if row["Id"] == model_id], status)
    spelling = model_id.lower()
    ceiling = min(
        int((capabilities.get(engine, {}).get("models") or {}).get(row["Id"], {})
            .get("maxOutputTokens", DEFAULT_OUTPUT_CEILING))
        for engine, row in rows if any(name.lower() == spelling for name in [row["Id"], *row["Aliases"]])
    )
    output = min(ceiling, max(1, window // 4, window - 32768))
    return "air", origin + "/v1", key, model_id, window, output, {"providers": {}}
