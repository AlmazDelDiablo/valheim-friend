"""python3 test_bot.py — проверка клиента без игры."""
import importlib.machinery, importlib.util

loader = importlib.machinery.SourceFileLoader("bot", "./bot")
bot = importlib.util.module_from_spec(importlib.util.spec_from_loader("bot", loader))
loader.exec_module(bot)

assert bot.parse(["id=123:45", "x=-1.5", "count=20", "item=Wood"]) == {"id": "123:45", "x": -1.5, "count": 20, "item": "Wood"}
assert bot.parse(['steps=[{"cmd":"stop"}]']) == {"steps": [{"cmd": "stop"}]}
run = {"ok": True, "ready": True, "hp": 25, "maxHp": 25, "action": {"status": "running"}}
assert bot.wake(run, run) is None
assert bot.wake(run, {**run, "hp": 8}) == "losing health"
assert bot.wake({**run, "hp": 8}, {**run, "hp": 8}) is None  # здоровье и было низким, но не падает
assert bot.wake(run, {**run, "action": {"status": "failed"}}) == "action finished"
assert bot.wake(run, {"ok": False}) == "error"
idle = {**run, "action": {"status": "idle"}}
said = lambda who: bot.mark({**idle, "chat": [{"from": "x", "id": who, "text": "иди сюда"}]}, {"local", "Steam_1"})
assert bot.wake(idle, idle, listen=True) is None
assert bot.wake(idle, said("Steam_1"), listen=True) == "chat"
assert bot.wake(idle, said("Steam_2"), listen=True) is None  # чужой не командует
print("ok")
