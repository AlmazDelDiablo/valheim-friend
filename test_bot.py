"""python3 test_bot.py — проверка клиента без игры."""
import importlib.machinery, importlib.util

loader = importlib.machinery.SourceFileLoader("bot", "./bot")
bot = importlib.util.module_from_spec(importlib.util.spec_from_loader("bot", loader))
loader.exec_module(bot)

assert bot.parse(["id=123:45", "x=-1.5", "count=20", "item=Wood"]) == {"id": "123:45", "x": -1.5, "count": 20, "item": "Wood"}
run = {"ok": True, "ready": True, "hp": 25, "maxHp": 25, "action": {"status": "running"}}
assert bot.wake(run, run) is None
assert bot.wake(run, {**run, "hp": 8}) == "losing health"
assert bot.wake({**run, "hp": 8}, {**run, "hp": 8}) is None  # здоровье и было низким, но не падает
assert bot.wake(run, {**run, "action": {"status": "failed"}}) == "action finished"
assert bot.wake(run, {"ok": False}) == "error"
print("ok")
