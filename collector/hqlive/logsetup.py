import logging
import traceback
from logging.handlers import RotatingFileHandler


def setup(data, machine):
    folder = data / "logs"
    folder.mkdir(parents=True, exist_ok=True)
    logger = logging.getLogger(f"hqlive.{data}.{machine}")
    if not logger.handlers:
        handler = RotatingFileHandler(folder / f"collector-{machine}.log",
                                      maxBytes=1024 * 1024, backupCount=5, encoding="utf-8")
        handler.setFormatter(logging.Formatter("%(asctime)s %(levelname)s %(message)s"))
        logger.addHandler(handler)
        logger.setLevel(logging.INFO)
        logger.propagate = False
    return logger


def log_exception(logger, label, error):
    # Exception messages can quote source data. Retain traceback locations only.
    frames = traceback.extract_tb(error.__traceback__)
    locations = "\n".join(f'  File "{frame.filename}", line {frame.lineno}, in {frame.name}'
                          for frame in frames)
    logger.error("%s\nTraceback (most recent call last):\n%s\n%s",
                 label, locations, type(error).__name__)
