#!/usr/bin/env python3
"""Runtime de prueba: habla JSONL, devuelve texto local y nunca llama a un modelo."""
import json
import sys

def send(value):
    print(json.dumps(value), flush=True)

for line in sys.stdin:
    command=json.loads(line)
    kind=command.get("type")
    send({"type":"response","command":kind,"id":command.get("id"),"success":True})
    if kind=="prompt":
        send({"type":"agent_start"})
        message=command.get("message","")
        if "/dev/" in message:
            # Un bash que nombra dispositivos (regresion: colgaba el bucle de lectura de la API).
            send({"type":"tool_execution_start","toolCallId":"call_dev","toolName":"bash","args":{"command":message}})
            send({"type":"tool_execution_end","toolCallId":"call_dev","toolName":"bash","result":"crw------- /dev/console"})
        send({"type":"message_end","message":{"role":"assistant","timestamp":1,
            "content":[{"type":"text","text":"Fake echo: "+command.get("message","")}],"stopReason":"stop"}})
        send({"type":"agent_settled"})
    elif kind=="abort":
        send({"type":"agent_settled"})
