from dataclasses import dataclass

TOKEN_FIELDS = ("input", "output", "cache_read", "cache_write", "reasoning", "total")


def tokens(input=0, output=0, cache_read=0, cache_write=0, reasoning=0):
    return dict(input=input, output=output, cache_read=cache_read,
                cache_write=cache_write, reasoning=reasoning,
                total=input + output + cache_read + cache_write)


@dataclass
class Run:
    id: str
    tool: str
    kind: str
    machine: str
    status: str
    status_detail: str
    title: str
    project: str
    cwd: str
    branch: str | None
    model: str | None
    models: list[str]
    effort: str | None
    entrypoint: str | None
    started_at: str
    updated_at: str
    ended_at: str | None
    duration_s: int
    tokens: dict[str, int]
    cost_usd: float | None
    cost_source: str | None
    tool_calls: int
    parent_id: str | None
    children: list[str]
    task_excerpt: str
    report_excerpt: str
    source_path: str
    idle_since: str | None = None

    def to_dict(self):
        return dict(vars(self), models=self.models.copy(), tokens=self.tokens.copy(),
                    children=self.children.copy())


@dataclass
class UsageRow:
    run_id: str
    day: str
    model: str
    tool: str
    machine: str
    project: str
    input: int
    output: int
    cache_read: int
    cache_write: int
    reasoning: int
    total: int
    cost_usd: float | None
