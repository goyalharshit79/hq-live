from .source import SourceResult
from .util import iso_local, local_time, read_json

WINDOWS = ("five_hour", "seven_day")


def _statusline(path):
    data = read_json(path, {})
    samples = {}
    for name in WINDOWS:
        sample = data.get(name) or {}
        captured = sample.get("captured_at", data.get("captured_at"))
        used = sample.get("used_percentage", sample.get("used_pct"))
        if captured and type(used) in (int, float) and 0 <= used <= 100:
            reset = sample.get("resets_at")
            samples[name] = (iso_local(captured), "statusline", used,
                             iso_local(reset) if reset is not None else None)
    return samples


def _account(path):
    samples = _statusline(path)
    return {name: (stamp, "account", used, reset) for name, (stamp, _, used, reset) in samples.items()}


def _desktop(path):
    # Match hq.py's plan-usage reader: t is Unix ms and u holds sd/fh.
    samples = {}
    for row in read_json(path, {}).get("samples", []):
        usage = row.get("u")
        stamp = row.get("t")
        if not isinstance(usage, dict) or not stamp:
            continue
        for name, key in zip(WINDOWS, ("fh", "sd"), strict=True):
            used = usage.get(key)
            if type(used) in (int, float) and 0 <= used <= 100 and stamp > samples.get(name, (0,))[0]:
                samples[name] = (stamp, "desktop", used, None)
    return {name: (iso_local(stamp / 1000), source, used, reset)
            for name, (stamp, source, used, reset) in samples.items()}


def collect(ctx):
    sources = []
    errors = []
    statusline = ctx.config.data / "limits.json"
    try:
        sample = ctx.state.cached(statusline, _statusline)
        if sample is not None:
            sources.append(sample)
    except (OSError, ValueError, TypeError, AttributeError) as exc:
        errors.append(f"statusline: {type(exc).__name__}")
    try:
        sample = ctx.state.cached(ctx.config.data / "claude-usage.json", _account)
        if sample is not None:
            sources.append(sample)
    except (OSError, ValueError, TypeError, AttributeError) as exc:
        errors.append(f"account: {type(exc).__name__}")
    try:
        for account in ctx.config.claude_desktop_data.iterdir():
            if not account.is_dir():
                continue
            try:
                sample = ctx.state.cached(account / "plan-usage-history.json", _desktop)
                if sample is not None:
                    sources.append(sample)
            except (OSError, ValueError, TypeError, AttributeError) as exc:
                errors.append(f"desktop: {type(exc).__name__}")
    except FileNotFoundError:
        pass
    except (OSError, ValueError, TypeError, AttributeError) as exc:
        errors.append(f"desktop: {type(exc).__name__}")
    ctx.errors.extend(f"limits {message}" for message in errors)
    data = {}
    newest = None
    for name in WINDOWS:
        candidates = [source[name] for source in sources if name in source]
        if candidates:
            sample = max(candidates, key=lambda item: local_time(item[0]))
            stamp, source, used, reset = sample
            data[name] = {"used_pct": used, "resets_at": reset, "captured_at": stamp, "source": source}
            if newest is None or local_time(stamp) > local_time(newest):
                newest = stamp
                data.update(as_of=stamp, source=source)
    status = "ok" if data else "absent"
    if errors:
        status = f"error: {errors[0]}"
    return SourceResult(limits=data or None, status=status)
