-- A tiny script that touches the fake Roblox environment the way a real
-- payload does. It is not obfuscated: it is here so that the sandbox harness
-- of tools/verify_native.py is exercised (in CI and by hand) without needing
-- a protected sample.
local folder = Instance.new("Folder")
folder.Name = "selftest"
local frame = Instance.new("Frame")
frame.Parent = folder

task.spawn(function()
	task.wait(0)
end)

local n = 0
for i = 1, 3 do
	n = n + i
end
local vec = Vector3.new(n, 2, 3)
print("selftest", n, vec.X)
frame:Destroy()
