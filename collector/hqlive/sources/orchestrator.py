from ..source import SourceResult


def collect(ctx):
    return SourceResult(status="ok" if ctx.config.orchestrator_home.is_dir() else "absent")
