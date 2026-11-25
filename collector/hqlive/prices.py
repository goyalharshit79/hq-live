from fnmatch import fnmatchcase

from .util import read_json


def _rates(path):
    return read_json(path, {}).get("models", [])


class Prices:
    def __init__(self, path, *, state=None):
        self.models = [] if path is None else (state.cached(path, _rates, []) if state else _rates(path))
        self.rates = {}

    def rate(self, model):
        if model not in self.rates:
            self.rates[model] = next(
                (row for row in self.models if fnmatchcase(model, row["match"])), None)
        return self.rates[model]

    def cost(self, model, amounts, cache_5m=0, cache_1h=0):
        rates = self.rate(model or "")
        if rates is None:
            return None
        cost = sum(amounts[key] * rates.get(key, 0) for key in ("input", "output", "cache_read"))
        cache_write = amounts["cache_write"]
        if "cache_write" in rates:
            cost += cache_write * rates["cache_write"]
        else:
            cache_1h = min(cache_1h, max(0, cache_write - cache_5m))
            cache_5m = cache_write - cache_1h
            cost += (cache_5m * rates.get("cache_write_5m", 0)
                     + cache_1h * rates.get("cache_write_1h", 0))
        return cost / 1_000_000
