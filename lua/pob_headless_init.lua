-- Portable headless bootstrap for locally installed Path of Building 2
-- Expects global APP_LUA_DIR to be set before running this file.

arg = arg or { }

package.path = "./lua/?.lua;./lua/?/init.lua;./?.lua;" .. package.path
package.cpath = "./?.dll;" .. package.cpath

local luaDir = APP_LUA_DIR or error("APP_LUA_DIR not set")
dofile(luaDir .. "/_SimpleGraphic.def.lua")

function GetVirtualScreenSize()
	return 1920, 1080
end

__callbackTable__ = { }

function runCallback(name, ...)
	if __callbackTable__[name] then
		return __callbackTable__[name](...)
	elseif __mainObject__ and __mainObject__[name] then
		return __mainObject__[name](__mainObject__, ...)
	end
end

local l_require = require
function require(name)
	if name == "lcurl.safe" then
		return
	end
	return l_require(name)
end

dofile("Launch.lua")

-- Disable background update checks and network calls during headless runs
launch.CheckForUpdate = function() end
__mainObject__.continuousIntegrationMode = false

runCallback("OnInit")
runCallback("OnFrame")

if __mainObject__.promptMsg then
	error("PoB2 startup failed: " .. tostring(__mainObject__.promptMsg))
end

build = __mainObject__.main.modes["BUILD"]
