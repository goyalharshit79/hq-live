import ntpath


class Projects:
    def __init__(self, path=None, *, state=None):
        self.paths = []

    def match(self, cwd):
        if not cwd:
            return ""
        normalized = ntpath.normcase(ntpath.normpath(cwd))
        parts = normalized.split("\\")
        if "claude-data" in parts and "scratch-workspaces" in parts[parts.index("claude-data") + 1:]:
            return "scratch"
        return ntpath.basename(ntpath.normpath(cwd))
