import asyncio
async def m():
    p = await asyncio.create_subprocess_exec('cmd', '/c', 'echo hi', stdout=asyncio.subprocess.PIPE)
    print(await p.communicate())
asyncio.run(m())
