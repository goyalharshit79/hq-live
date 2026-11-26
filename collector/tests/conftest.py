def pytest_configure(config):
    config.addinivalue_line("markers", "slow: synthetic collector performance benchmark")
