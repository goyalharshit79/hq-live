from ..source import SourceResult


def collect(ctx):
    return SourceResult(status="ok" if ctx.config.opencode_db.is_file() else "absent")
