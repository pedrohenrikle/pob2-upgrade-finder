-- Reusable JSON-in / JSON-out evaluation engine running inside PoB2 headless LuaJIT state.
local dkjson = require("dkjson")
local tradeHelpers = LoadModule("Classes/TradeHelpers")

local ALL_SLOTS = {
	"Weapon 1", "Weapon 2", "Weapon 1 Swap", "Weapon 2 Swap",
	"Helmet", "Body Armour", "Gloves", "Boots", "Amulet", "Ring 1", "Ring 2", "Belt"
}

local function slotWeaponSet(slotName)
	if slotName == "Weapon 1" or slotName == "Weapon 2" then return 1 end
	if slotName == "Weapon 1 Swap" or slotName == "Weapon 2 Swap" then return 2 end
	return nil
end

local function hasEquippedWeaponSet(ws)
	if not build or not build.itemsTab or not build.itemsTab.slots then return false end
	local names = ws == 2 and { "Weapon 1 Swap", "Weapon 2 Swap" } or { "Weapon 1", "Weapon 2" }
	for _, sName in ipairs(names) do
		local slot = build.itemsTab.slots[sName]
		if slot and slot.selItemId ~= 0 and build.itemsTab.items[slot.selItemId] then
			return true
		end
	end
	return false
end

local STATE = {
	sourceType = nil,
	sourceLabel = nil,
	sourcePath = nil,
	charName = "",
	className = "",
	league = "Conquerors of Wraeclast",
	level = 1,
	enemyLevel = 1,
	mainSkillIdx = 1,
	secSkillIdx = 1,
	mainSkillEntry = nil,
	secSkillEntry = nil,
	mainIsFullDps = false,
	secIsFullDps = false,
	fullDpsRefSkill = nil,
	mainSkillWs = 1,
	secSkillWs = 1,
	mainSkillName = "",
	secSkillName = "",
	archetype = "attack",
	baseMain = nil,
	baseSec = nil,
	setBestSkillIdx = {},
	setBestSkillEntry = {},
	setBestBase = {},
}

local function stripColorCodes(s)
	if not s then return "" end
	local cleaned = tostring(s):gsub("%^x%x%x%x%x%x", ""):gsub("%^%d", "")
	return cleaned:match("^%s*(.-)%s*$") or ""
end

local function effectiveDps(o, isFullDps)
	if not o then return 0 end
	if isFullDps then
		return o.FullDPS or o.fullDPS or 0
	end
	return o.CombinedDPS or o.combinedDPS or 0
end

local function extractSkillDpsList(o)
	local out = {}
	if not o or type(o.SkillDPS) ~= "table" then return out end
	for _, s in ipairs(o.SkillDPS) do
		local cnt = tonumber(s.count) or 1
		local rawDps = tonumber(s.dps) or 0
		local total = rawDps * cnt
		if total > 0 then
			local nm = stripColorCodes(s.name or s.source or "")
			if nm == "" then nm = "Skill" end
			table.insert(out, {
				name = nm,
				dps = total,
				count = cnt,
				skillPart = s.skillPart or "",
				source = s.source or "",
			})
		end
	end
	return out
end

local function sameSkillEntry(a, b)
	if not a and not b then return true end
	if not a or not b then return false end
	if (a.isFullDps == true) ~= (b.isFullDps == true) then return false end
	if a.isFullDps then return true end
	return a.index == b.index and (a.activeSkillIdx or 1) == (b.activeSkillIdx or 1)
end

local function getDisplaySkillName(activeSkill)
	if not activeSkill then return "" end
	if build.calcsTab and build.calcsTab.calcs and build.calcsTab.calcs.getActiveSkillDisplayName then
		local okN, resN = pcall(build.calcsTab.calcs.getActiveSkillDisplayName, activeSkill)
		if okN and resN then return stripColorCodes(resN) end
	end
	if activeSkill.activeEffect and activeSkill.activeEffect.grantedEffect then
		return stripColorCodes(activeSkill.activeEffect.grantedEffect.name or "")
	end
	return ""
end

local function selectSkillEntry(entry)
	local target = entry
	if not target or target.isFullDps then
		target = STATE.fullDpsRefSkill
	end
	if not target or not build.skillsTab or not build.skillsTab.socketGroupList then return end
	local groups = build.skillsTab.socketGroupList
	local wantRaw = target.rawName or ""

	local chosenIdx = target.index
	local chosenSub = target.activeSkillIdx or 1
	local grp = chosenIdx and groups[chosenIdx] or nil

	-- Verify stored (index, activeSkillIdx) still matches target.rawName in case replacing an item shifted item-granted skill groups.
	local matches = false
	if grp then
		if type(grp.displaySkillList) == "table" and #grp.displaySkillList > 0 then
			if chosenSub <= #grp.displaySkillList then
				local nm = getDisplaySkillName(grp.displaySkillList[chosenSub])
				if wantRaw == "" or nm == wantRaw then
					matches = true
				end
			end
		else
			matches = true
		end
	end

	if not matches and wantRaw ~= "" then
		for gi, g in ipairs(groups) do
			if type(g.displaySkillList) == "table" then
				for si, act in ipairs(g.displaySkillList) do
					if getDisplaySkillName(act) == wantRaw then
						chosenIdx = gi
						chosenSub = si
						grp = g
						matches = true
						break
					end
				end
			end
			if matches then break end
		end
	end

	if not chosenIdx or chosenIdx < 1 or not grp then return end
	if type(grp.displaySkillList) == "table" and #grp.displaySkillList > 0 and chosenSub > #grp.displaySkillList then
		chosenSub = 1
	end
	grp.mainActiveSkill = chosenSub
	grp.mainActiveSkillCalcs = chosenSub
	build.mainSocketGroup = chosenIdx
end

local function readFile(path)
	local f = assert(io.open(path, "r"))
	local data = f:read("*a")
	f:close()
	return data
end

local function writeFile(path, text)
	local f = assert(io.open(path, "w"))
	f:write(text)
	f:close()
end

local function extractMetrics(o, isFullDps)
	local combined = o.CombinedDPS or 0
	local full = o.FullDPS or 0
	return {
		combinedDPS = combined,
		totalDPS = o.TotalDPS or 0,
		averageHit = o.AverageHit or 0,
		averageDamage = o.AverageDamage or 0,
		critChance = o.CritChance or 0,
		preEffectiveCritChance = o.PreEffectiveCritChance or 0,
		critMultiplier = (o.CritMultiplier or 1) * 100,
		totalDotDPS = o.TotalDotDPS or o.TotalDot or 0,
		igniteDPS = o.IgniteDPS or 0,
		bleedDPS = o.BleedDPS or 0,
		poisonDPS = o.PoisonDPS or 0,
		impaleDPS = o.ImpaleDPS or 0,
		cullingDPS = o.CullingDPS or 0,
		fullDPS = full,
		fullDotDPS = o.FullDotDPS or 0,
		effectiveDPS = isFullDps and full or combined,
		hitChance = o.HitChance or 0,
		speed = o.Speed or 0,
		totalEHP = o.TotalEHP or 0,
		life = o.Life or 0,
		energyShield = o.EnergyShield or 0,
		evasion = o.Evasion or 0,
		armour = o.Armour or 0,
		fireResist = o.FireResist or 0,
		coldResist = o.ColdResist or 0,
		lightningResist = o.LightningResist or 0,
		chaosResist = o.ChaosResist or 0,
		str = o.Str or 0,
		reqStr = o.ReqStr or 0,
		dex = o.Dex or 0,
		reqDex = o.ReqDex or 0,
		int = o.Int or 0,
		reqInt = o.ReqInt or 0,
		spirit = o.Spirit or 0,
	}
end

local function pct(newVal, baseVal)
	if not baseVal or baseVal == 0 then return 0 end
	return ((newVal - baseVal) / baseVal) * 100
end

local function attrDeficit(o)
	if not o then return 0, 0, 0 end
	local str = o.Str or o.str or 0
	local reqStr = o.ReqStr or o.reqStr or 0
	local dex = o.Dex or o.dex or 0
	local reqDex = o.ReqDex or o.reqDex or 0
	local int = o.Int or o.int or 0
	local reqInt = o.ReqInt or o.reqInt or 0
	return math.max(0, reqStr - str), math.max(0, reqDex - dex), math.max(0, reqInt - int)
end

local function isUsable(o)
	local dStr, dDex, dInt = attrDeficit(o)
	return dStr == 0 and dDex == 0 and dInt == 0
end

local function isCompatibleWithBase(o, baseO)
	local nStr, nDex, nInt = attrDeficit(o)
	local bStr, bDex, bInt = attrDeficit(baseO)
	return nStr <= bStr and nDex <= bDex and nInt <= bInt
end

local function detectArchetype()
	local env = build.calcsTab and build.calcsTab.mainEnv
	local mainSkill = env and env.player and env.player.mainSkill
	local flags = (mainSkill and mainSkill.skillFlags)
		or (mainSkill and mainSkill.activeEffect and mainSkill.activeEffect.statSet and mainSkill.activeEffect.statSet.skillFlags)
	if flags then
		if flags.minion then return "minion" end
		if flags.spell and not flags.attack then return "spell" end
	end
	local types = mainSkill and mainSkill.skillTypes
	if types and SkillType then
		if types[SkillType.Minion] then return "minion" end
		if types[SkillType.Spell] and not types[SkillType.Attack] then return "spell" end
	end
	return "attack"
end

local function getSkillListAndMatch(preferMain, preferSec)
	local list = {}
	local seenNames = {}
	local mainEntry, secEntry

	local function uniqueName(base)
		local nm = base
		if not seenNames[nm] then
			seenNames[nm] = 1
			return nm
		end
		local idx = seenNames[nm] + 1
		seenNames[nm] = idx
		return nm .. " (#" .. idx .. ")"
	end

	local origMain = build.mainSocketGroup or 1
	local origSubByGroup = {}
	for i, group in ipairs(build.skillsTab.socketGroupList) do
		origSubByGroup[i] = group.mainActiveSkill or 1
		local g = group.gemList and group.gemList[1]
		local groupBaseName = (g and g.nameSpec and g.nameSpec ~= "") and g.nameSpec or (group.label ~= "" and group.label or ("Skill " .. i))
		local supportCount = 0
		if group.gemList then
			for gi = 2, #group.gemList do
				if group.gemList[gi] and group.gemList[gi].enabled ~= false then
					supportCount = supportCount + 1
				end
			end
		end
		local isFromItem = (g and g.fromItem) == true
		local incFull = (group.includeInFullDPS == true)
		local displayList = group.displaySkillList
		if type(displayList) == "table" and #displayList > 0 then
			for subIdx, activeSkill in ipairs(displayList) do
				local rawName = ""
				if build.calcsTab and build.calcsTab.calcs and build.calcsTab.calcs.getActiveSkillDisplayName then
					local okN, resN = pcall(build.calcsTab.calcs.getActiveSkillDisplayName, activeSkill)
					if okN and resN then rawName = stripColorCodes(resN) end
				end
				if rawName == "" and activeSkill.activeEffect and activeSkill.activeEffect.grantedEffect then
					rawName = stripColorCodes(activeSkill.activeEffect.grantedEffect.name or "")
				end
				if rawName == "" then rawName = groupBaseName end

				local label = rawName
				if #displayList > 1 and rawName ~= groupBaseName and groupBaseName ~= "" and not groupBaseName:find("^Skill ") then
					label = rawName .. " (" .. groupBaseName .. ")"
				end
				local entryName = uniqueName(label)
				local isDefault = (group.source == "Default Attack") or (rawName == "Bow Shot" or rawName == "Default Attack" or rawName == "Mace Strike" or rawName == "Spear Stab" or rawName == "Crossbow Shot" or rawName == "Quarterstaff Strike" or rawName == "Dagger Stab")
				local entry = {
					index = i,
					activeSkillIdx = subIdx,
					name = entryName,
					rawName = rawName,
					enabled = group.enabled ~= false,
					fromItem = isFromItem,
					isDefault = isDefault,
					isFullDps = false,
					includeInFullDPS = incFull,
					supportCount = supportCount,
				}
				table.insert(list, entry)
				if preferMain and preferMain ~= "" and (entryName == preferMain or (#displayList == 1 and groupBaseName == preferMain)) then
					mainEntry = entry
				end
				if preferSec and preferSec ~= "" and (entryName == preferSec or (#displayList == 1 and groupBaseName == preferSec)) then
					secEntry = entry
				end
			end
		else
			local entryName = uniqueName(groupBaseName)
			local isDefault = (group.source == "Default Attack") or (groupBaseName == "Bow Shot" or groupBaseName == "Default Attack" or groupBaseName == "Mace Strike" or groupBaseName == "Spear Stab" or groupBaseName == "Crossbow Shot" or groupBaseName == "Quarterstaff Strike" or groupBaseName == "Dagger Stab")
			local entry = {
				index = i,
				activeSkillIdx = 1,
				name = entryName,
				rawName = groupBaseName,
				enabled = group.enabled ~= false,
				fromItem = isFromItem,
				isDefault = isDefault,
				isFullDps = false,
				includeInFullDPS = incFull,
				supportCount = supportCount,
			}
			table.insert(list, entry)
			if preferMain and preferMain ~= "" and entryName == preferMain then mainEntry = entry end
			if preferSec and preferSec ~= "" and entryName == preferSec then secEntry = entry end
		end
	end

	-- Scan all enabled skills (including sub-skills inside displaySkillList) and read Full DPS roll-up.
	local ranked = {}
	STATE.setBestSkillIdx = {}
	STATE.setBestSkillEntry = {}
	STATE.setBestBase = {}
	STATE.fullDpsRefSkill = nil

	local buildFullDps = (build.calcsTab and build.calcsTab.mainOutput and build.calcsTab.mainOutput.FullDPS) or 0
	local buildFullDpsSkills = extractSkillDpsList(build.calcsTab and build.calcsTab.mainOutput)
	local hasSet2 = hasEquippedWeaponSet(2)

	for _, s in ipairs(list) do
		if s.enabled and s.name ~= "" and not s.name:find("^Skill ") and s.rawName ~= "Thorns" then
			selectSkillEntry(s)
			build.buildFlag = true
			local ok = pcall(runCallback, "OnFrame")
			local out = ok and build.calcsTab.mainOutput or nil
			local dps = out and (out.CombinedDPS or 0) or 0
			local fDps = out and (out.FullDPS or 0) or 0
			if fDps > buildFullDps then
				buildFullDps = fDps
				buildFullDpsSkills = extractSkillDpsList(out)
			end
			local ws = (ok and build.calcsTab.mainEnv and build.calcsTab.mainEnv.weaponSet) or 1
			if dps > 0 then
				table.insert(ranked, {
					entry = s,
					index = s.index,
					activeSkillIdx = s.activeSkillIdx,
					name = s.name,
					dps = dps,
					isDefault = s.isDefault,
					includeInFullDPS = s.includeInFullDPS,
					supportCount = s.supportCount,
					weaponSet = ws,
					metrics = extractMetrics(out, false),
				})
			end
		end
	end

	-- Restore original saved sub-skill indices on groups after scanning
	for i, group in ipairs(build.skillsTab.socketGroupList) do
		local subIdx = origSubByGroup[i] or 1
		group.mainActiveSkill = subIdx
		group.mainActiveSkillCalcs = subIdx
	end

	table.sort(ranked, function(a, b)
		if a.isDefault ~= b.isDefault then return not a.isDefault end
		return a.dps > b.dps
	end)

	for _, r in ipairs(ranked) do
		if not STATE.setBestSkillEntry[r.weaponSet] then
			STATE.setBestSkillIdx[r.weaponSet] = r.index
			STATE.setBestSkillEntry[r.weaponSet] = r.entry
			STATE.setBestBase[r.weaponSet] = r.metrics
		end
		if not STATE.fullDpsRefSkill and r.includeInFullDPS then
			STATE.fullDpsRefSkill = r.entry
		end
	end
	if not STATE.fullDpsRefSkill and ranked[1] then
		STATE.fullDpsRefSkill = ranked[1].entry
	end

	-- Prepend virtual Full DPS entry when PoB2 Full DPS is populated (> 0)
	local fullDpsEntry = nil
	if buildFullDps > 0 then
		fullDpsEntry = {
			index = 0,
			activeSkillIdx = 1,
			name = "Full DPS (PoB2)",
			rawName = "Full DPS (PoB2)",
			enabled = true,
			fromItem = false,
			isDefault = false,
			isFullDps = true,
			includeInFullDPS = true,
			supportCount = 0,
		}
		table.insert(list, 1, fullDpsEntry)
		if preferMain == "Full DPS (PoB2)" then mainEntry = fullDpsEntry end
		if preferSec == "Full DPS (PoB2)" then secEntry = fullDpsEntry end
	end

	if not mainEntry then
		local topSingle = ranked[1]
		local topSingleDps = (topSingle and not topSingle.isDefault) and topSingle.dps or 0
		if fullDpsEntry and (buildFullDps > topSingleDps * 1.02 or topSingleDps == 0) then
			mainEntry = fullDpsEntry
		end
	end

	if not mainEntry then
		if origMain then
			local origSub = origSubByGroup[origMain] or 1
			for _, r in ipairs(ranked) do
				if r.index == origMain and r.activeSkillIdx == origSub then
					local isDedicatedBasic = r.isDefault and r.supportCount >= 3 and (not ranked[1] or ranked[1].isDefault or r.dps >= ranked[1].dps)
					if not r.isDefault or isDedicatedBasic then
						mainEntry = r.entry
					end
					break
				end
			end
		end
		if not mainEntry and ranked[1] then mainEntry = ranked[1].entry end
	end

	if not mainEntry then
		mainEntry = list[1] or { index = 1, activeSkillIdx = 1, name = "Skill 1", isFullDps = false }
	end

	local mainWs = 1
	local refForWs = mainEntry.isFullDps and STATE.fullDpsRefSkill or mainEntry
	if refForWs then
		local matchedMain = false
		for _, r in ipairs(ranked) do
			if sameSkillEntry(r.entry, refForWs) then
				mainWs = r.weaponSet
				matchedMain = true
				break
			end
		end
		if not matchedMain then
			selectSkillEntry(refForWs)
			build.buildFlag = true
			local ok = pcall(runCallback, "OnFrame")
			mainWs = (ok and build.calcsTab.mainEnv and build.calcsTab.mainEnv.weaponSet) or 1
		end
	end

	if not secEntry then
		if mainEntry.isFullDps then
			if hasSet2 then
				for _, r in ipairs(ranked) do
					if r.weaponSet ~= mainWs then
						secEntry = r.entry
						break
					end
				end
			end
			if not secEntry then
				secEntry = STATE.fullDpsRefSkill or (ranked[1] and ranked[1].entry) or mainEntry
			end
		else
			if hasSet2 then
				for _, r in ipairs(ranked) do
					if not sameSkillEntry(r.entry, mainEntry) and r.weaponSet ~= mainWs then
						secEntry = r.entry
						break
					end
				end
			end
			if not secEntry then
				for _, r in ipairs(ranked) do
					if not sameSkillEntry(r.entry, mainEntry) then
						secEntry = r.entry
						break
					end
				end
			end
			secEntry = secEntry or mainEntry
		end
	end

	selectSkillEntry(mainEntry)
	return list, mainEntry, secEntry
end

-- PoB2 XML exports can duplicate item-granted skills as source="" groups without fromItem="true",
-- causing CalcSetup to add bogus gem attribute requirements (e.g. Lv 18 Heralds from The Coming Calamity).
local function markItemGrantedSkills()
	if not build or not build.skillsTab or not build.skillsTab.socketGroupList then return end

	local idCounts = {}
	local nameCounts = {}
	if build.itemsTab and build.itemsTab.slots and build.itemsTab.items then
		for _, s in ipairs(ALL_SLOTS) do
			local slot = build.itemsTab.slots[s]
			local item = slot and slot.selItemId ~= 0 and build.itemsTab.items[slot.selItemId] or nil
			if item then
				local foundAny = false
				if type(item.grantedSkills) == "table" and #item.grantedSkills > 0 then
					for _, gs in ipairs(item.grantedSkills) do
						local lv = tonumber(gs.level) or 0
						if gs.skillId and gs.skillId ~= "" then
							local k = gs.skillId .. "|" .. tostring(lv)
							idCounts[k] = (idCounts[k] or 0) + 1
							foundAny = true
							local eff = data and data.skills and data.skills[gs.skillId]
							if eff and eff.name and eff.name ~= "" then
								local nk = eff.name:lower() .. "|" .. tostring(lv)
								nameCounts[nk] = (nameCounts[nk] or 0) + 1
							end
						end
						if gs.legacySkillId and gs.legacySkillId ~= "" then
							local lk = gs.legacySkillId .. "|" .. tostring(lv)
							idCounts[lk] = (idCounts[lk] or 0) + 1
						end
					end
				end
				if not foundAny and type(item.rawLines) == "table" then
					for _, line in ipairs(item.rawLines) do
						local clean = line:gsub("^%b{}", "")
						local lvStr, nm = clean:match("^Grants Skill:%s*Level%s+(%d+)%s+(.+)$")
						if lvStr and nm then
							local nk = nm:match("^%s*(.-)%s*$"):lower() .. "|" .. tostring(tonumber(lvStr) or 0)
							nameCounts[nk] = (nameCounts[nk] or 0) + 1
						end
					end
				end
			end
		end
	end

	for _, group in ipairs(build.skillsTab.socketGroupList) do
		local g = group.gemList and group.gemList[1]
		if g then
			if (group.source and (group.source:find("^Item:") or group.source == "Default Attack")) or g.fromItem then
				g.fromItem = true
			elseif not group.source or group.source == "" then
				local lv = tonumber(g.level) or 0
				local gid = (g.skillId and g.skillId ~= "" and g.skillId)
					or (g.gemData and g.gemData.grantedEffectId and g.gemData.grantedEffectId ~= "" and g.gemData.grantedEffectId)
					or ""
				local nm = (g.nameSpec and g.nameSpec ~= "") and g.nameSpec or (g.grantedEffect and g.grantedEffect.name) or ""
				local ik = gid ~= "" and (gid .. "|" .. tostring(lv)) or nil
				local nk = nm ~= "" and (nm:lower() .. "|" .. tostring(lv)) or nil
				if ik and idCounts[ik] and idCounts[ik] > 0 then
					g.fromItem = true
					idCounts[ik] = idCounts[ik] - 1
					if nk and nameCounts[nk] and nameCounts[nk] > 0 then
						nameCounts[nk] = nameCounts[nk] - 1
					end
				elseif nk and nameCounts[nk] and nameCounts[nk] > 0 then
					g.fromItem = true
					nameCounts[nk] = nameCounts[nk] - 1
				end
			end
		end
	end
end

local function reloadRawBuild()
	if not STATE.sourcePath then error("No build loaded") end
	if GlobalCache and GlobalCache.cachedData then
		wipeGlobalCache()
	end
	local xmlText = readFile(STATE.sourcePath)
	__mainObject__.main:SetMode("BUILD", false, STATE.sourceLabel or "XML Build", xmlText)
	runCallback("OnFrame")
	markItemGrantedSkills()
	STATE.charName = build.buildName or STATE.sourceLabel or "Build"
	STATE.className = build.spec and build.spec.curAscendClassName or ""
	STATE.level = build.characterLevel or 1
	if build.importTab and build.importTab.lastLeague and build.importTab.lastLeague ~= "" then
		STATE.league = build.importTab.lastLeague
	end
	if STATE.enemyLevel and STATE.enemyLevel > 0 then
		build.configTab.input.enemyLevel = STATE.enemyLevel
	end
	build.configTab:BuildModList()
	build.buildFlag = true
	runCallback("OnFrame")
end

local function captureSnapshot(skillList)
	selectSkillEntry(STATE.mainSkillEntry)
	build.buildFlag = true
	runCallback("OnFrame")
	STATE.baseMain = extractMetrics(build.calcsTab.mainOutput, STATE.mainIsFullDps)
	local fullDpsSkills = extractSkillDpsList(build.calcsTab.mainOutput)
	STATE.mainSkillWs = (build.calcsTab.mainEnv and build.calcsTab.mainEnv.weaponSet) or 1
	STATE.archetype = detectArchetype()

	selectSkillEntry(STATE.secSkillEntry)
	build.buildFlag = true
	runCallback("OnFrame")
	STATE.baseSec = extractMetrics(build.calcsTab.mainOutput, STATE.secIsFullDps)
	STATE.secSkillWs = (build.calcsTab.mainEnv and build.calcsTab.mainEnv.weaponSet) or 1

	selectSkillEntry(STATE.mainSkillEntry)
	build.buildFlag = true
	runCallback("OnFrame")

	local nodeCount = 0
	if build.spec and build.spec.allocNodes then
		for _ in pairs(build.spec.allocNodes) do nodeCount = nodeCount + 1 end
	end

	local gear = {}
	local jewelSlots = {}
	for _, s in ipairs(ALL_SLOTS) do
		local slot = build.itemsTab.slots[s]
		local item = slot and slot.selItemId ~= 0 and build.itemsTab.items[slot.selItemId] or nil
		local queryStr, catLabel
		local itemType = item and (item.type or (item.base and item.base.type)) or ""
		if item then
			queryStr, catLabel = tradeHelpers.getTradeCategory(s, item)
			if not queryStr and slotWeaponSet(s) then
				if itemType == "Warstaff" then queryStr, catLabel = "weapon.warstaff", "Quarterstaff"
				elseif itemType == "Buckler" then queryStr, catLabel = "armour.buckler", "Buckler"
				end
			end
		end
		table.insert(gear, {
			slot = s,
			name = item and item.name or "(empty)",
			baseName = item and item.baseName or "",
			itemLevel = item and item.itemLevel or 0,
			itemType = itemType,
			tradeCategory = queryStr or "",
			categoryLabel = catLabel or "",
			slotGroup = "gear",
			weaponSet = slotWeaponSet(s) or 0,
			isEmpty = not item,
		})
	end

	-- All unlocked jewel sockets (allocated passive-tree sockets + active item jewel sockets)
	if build.itemsTab and build.itemsTab.orderedSlots and build.spec and build.spec.allocNodes then
		local treeJewels = {}
		local itemJewels = {}
		local seenJewel = {}
		for _, slot in ipairs(build.itemsTab.orderedSlots) do
			if slot.nodeId and build.spec.allocNodes[slot.nodeId] and not seenJewel[slot.slotName] then
				seenJewel[slot.slotName] = true
				table.insert(treeJewels, slot)
			elseif slot.slotName and slot.slotName:find("Jewel Socket") and not slot.inactive and not seenJewel[slot.slotName] then
				local okShown, isShown = true, true
				if type(slot.shown) == "function" then
					okShown, isShown = pcall(slot.shown)
				end
				if okShown and isShown then
					seenJewel[slot.slotName] = true
					table.insert(itemJewels, slot)
				end
			end
		end
		table.sort(treeJewels, function(a, b) return (a.nodeId or 0) < (b.nodeId or 0) end)
		table.sort(itemJewels, function(a, b) return tostring(a.slotName) < tostring(b.slotName) end)
		for _, slot in ipairs(treeJewels) do
			local itemId = (build.spec.jewels and build.spec.jewels[slot.nodeId]) or slot.selItemId or 0
			local item = itemId ~= 0 and build.itemsTab.items[itemId] or nil
			table.insert(jewelSlots, slot.slotName)
			table.insert(gear, {
				slot = slot.slotName,
				name = item and item.name or "(empty)",
				baseName = item and item.baseName or "",
				itemLevel = item and item.itemLevel or 0,
				itemType = item and (item.type or "Jewel") or "Jewel",
				tradeCategory = "jewel",
				categoryLabel = "Jewel",
				slotGroup = "jewel",
				weaponSet = 0,
				isEmpty = not item,
			})
		end
		for _, slot in ipairs(itemJewels) do
			local item = slot.selItemId and slot.selItemId ~= 0 and build.itemsTab.items[slot.selItemId] or nil
			table.insert(jewelSlots, slot.slotName)
			table.insert(gear, {
				slot = slot.slotName,
				name = item and item.name or "(empty)",
				baseName = item and item.baseName or "",
				itemLevel = item and item.itemLevel or 0,
				itemType = item and (item.type or "Jewel") or "Jewel",
				tradeCategory = "jewel",
				categoryLabel = "Jewel",
				slotGroup = "jewel",
				weaponSet = 0,
				isEmpty = not item,
			})
		end
	end

	-- Flasks (Life / Mana)
	for _, fSpec in ipairs({ { slot = "Flask 1", cat = "flask.life", label = "LifeFlask" }, { slot = "Flask 2", cat = "flask.mana", label = "ManaFlask" } }) do
		local slot = build.itemsTab.slots[fSpec.slot]
		local item = slot and slot.selItemId ~= 0 and build.itemsTab.items[slot.selItemId] or nil
		table.insert(gear, {
			slot = fSpec.slot,
			name = item and item.name or "(empty)",
			baseName = item and item.baseName or "",
			itemLevel = item and item.itemLevel or 0,
			itemType = item and (item.type or "Flask") or "Flask",
			tradeCategory = fSpec.cat,
			categoryLabel = fSpec.label,
			slotGroup = "flask",
			weaponSet = 0,
			isEmpty = not item,
		})
	end

	-- Always expose at least 3 Charm slots (up to 6 if belt/tree unlocks more)
	local charmLimit = (build.itemsTab.activeItemSet and build.itemsTab.activeItemSet.charmLimit) or 0
	if charmLimit < 1 and build.calcsTab.mainEnv and build.calcsTab.mainEnv.modDB then
		charmLimit = build.calcsTab.mainEnv.modDB:Sum("BASE", nil, "CharmSlots") or 0
	end
	charmLimit = math.max(3, math.min(6, math.floor(charmLimit + 0.5)))
	for ci = 1, 6 do
		local sl = build.itemsTab.slots["Charm " .. ci]
		if sl and sl.selItemId ~= 0 and build.itemsTab.items[sl.selItemId] and ci > charmLimit then
			charmLimit = ci
		end
	end
	for ci = 1, charmLimit do
		local cSlotName = "Charm " .. ci
		local slot = build.itemsTab.slots[cSlotName]
		local item = slot and slot.selItemId ~= 0 and build.itemsTab.items[slot.selItemId] or nil
		table.insert(gear, {
			slot = cSlotName,
			name = item and item.name or "(empty)",
			baseName = item and item.baseName or "",
			itemLevel = item and item.itemLevel or 0,
			itemType = item and (item.type or "Charm") or "Charm",
			tradeCategory = "flask.charm",
			categoryLabel = "Charm",
			slotGroup = "charm",
			weaponSet = 0,
			isEmpty = not item,
		})
	end

	local mainName = (STATE.mainSkillEntry and STATE.mainSkillEntry.name) or ""
	local secName = (STATE.secSkillEntry and STATE.secSkillEntry.name) or ""
	STATE.mainSkillName = mainName
	STATE.secSkillName = secName

	-- Compute exact per-item attribute contributions using PoB2's calculator on the active weapon set
	local attrSlots = STATE.mainSkillWs == 2
		and { "Weapon 1 Swap", "Weapon 2 Swap", "Helmet", "Body Armour", "Gloves", "Boots", "Amulet", "Ring 1", "Ring 2", "Ring 3", "Belt" }
		or { "Weapon 1", "Weapon 2", "Helmet", "Body Armour", "Gloves", "Boots", "Amulet", "Ring 1", "Ring 2", "Ring 3", "Belt" }
	for _, js in ipairs(jewelSlots) do
		table.insert(attrSlots, js)
	end

	local strItems, dexItems, intItems = {}, {}, {}
	local strFromItems, dexFromItems, intFromItems = 0, 0, 0
	local okCalc, calcAttr = pcall(function() return build.calcsTab:GetMiscCalculator() end)
	if okCalc and calcAttr then
		for _, s in ipairs(attrSlots) do
			local slot = build.itemsTab.slots[s]
			local itemId = slot and ((slot.nodeId and build.spec and build.spec.jewels and build.spec.jewels[slot.nodeId]) or slot.selItemId) or 0
			local item = itemId ~= 0 and build.itemsTab.items[itemId] or nil
			if item then
				local okOut, outNoItem = pcall(calcAttr, { repSlotName = s, repItem = nil })
				if okOut and outNoItem then
					local dStr = math.floor((STATE.baseMain.str - (outNoItem.Str or 0)) + 0.5)
					local dDex = math.floor((STATE.baseMain.dex - (outNoItem.Dex or 0)) + 0.5)
					local dInt = math.floor((STATE.baseMain.int - (outNoItem.Int or 0)) + 0.5)
					if dStr ~= 0 then
						table.insert(strItems, { slot = s, itemName = item.name or item.baseName or s, value = dStr })
						strFromItems = strFromItems + dStr
					end
					if dDex ~= 0 then
						table.insert(dexItems, { slot = s, itemName = item.name or item.baseName or s, value = dDex })
						dexFromItems = dexFromItems + dDex
					end
					if dInt ~= 0 then
						table.insert(intItems, { slot = s, itemName = item.name or item.baseName or s, value = dInt })
						intFromItems = intFromItems + dInt
					end
				end
			end
		end
	end
	local function sortAttr(t)
		table.sort(t, function(a, b) return math.abs(a.value) > math.abs(b.value) end)
	end
	sortAttr(strItems); sortAttr(dexItems); sortAttr(intItems)

	local attributes = {
		str = {
			total = STATE.baseMain.str,
			required = STATE.baseMain.reqStr,
			fromItems = strFromItems,
			baseAndTree = math.max(0, math.floor(STATE.baseMain.str - strFromItems + 0.5)),
			items = strItems,
		},
		dex = {
			total = STATE.baseMain.dex,
			required = STATE.baseMain.reqDex,
			fromItems = dexFromItems,
			baseAndTree = math.max(0, math.floor(STATE.baseMain.dex - dexFromItems + 0.5)),
			items = dexItems,
		},
		int = {
			total = STATE.baseMain.int,
			required = STATE.baseMain.reqInt,
			fromItems = intFromItems,
			baseAndTree = math.max(0, math.floor(STATE.baseMain.int - intFromItems + 0.5)),
			items = intItems,
		},
	}

	local inp = (build.configTab and build.configTab.input) or {}
	local ph = (build.configTab and build.configTab.placeholder) or {}
	local effEnemyLv = (build.configTab and build.configTab.enemyLevel) or inp.enemyLevel or ph.enemyLevel or STATE.level
	local calcConfig = {
		enemyLevel = effEnemyLv,
		enemyFireResist = inp.enemyFireResist or ph.enemyFireResist or 0,
		enemyColdResist = inp.enemyColdResist or ph.enemyColdResist or 0,
		enemyLightningResist = inp.enemyLightningResist or ph.enemyLightningResist or 0,
		enemyChaosResist = inp.enemyChaosResist or ph.enemyChaosResist or 0,
		enemyEvasion = inp.enemyEvasion or ph.enemyEvasion or 0,
		enemyArmour = inp.enemyArmour or ph.enemyArmour or 0,
		enemyIsBoss = tostring(inp.enemyIsBoss or "None"),
		resistancePenalty = inp.resistancePenalty or ph.resistancePenalty or 0,
	}

	local dedupSkills = {}
	local seenItemSkills = {}
	for _, sk in ipairs(skillList) do
		local dto = {
			index = sk.index,
			name = sk.name,
			enabled = sk.enabled,
			fromItem = sk.fromItem,
			isFullDps = sk.isFullDps == true,
		}
		if sk.fromItem then
			if not seenItemSkills[sk.name] then
				seenItemSkills[sk.name] = true
				table.insert(dedupSkills, dto)
			end
		else
			table.insert(dedupSkills, dto)
		end
	end

	return {
		sourceType = STATE.sourceType,
		sourceLabel = STATE.sourceLabel,
		characterName = STATE.charName,
		className = STATE.className,
		league = STATE.league,
		level = STATE.level,
		enemyLevel = effEnemyLv,
		allocatedNodes = nodeCount,
		archetype = STATE.archetype,
		mainSkillName = mainName,
		secondarySkillName = secName,
		useFullDps = STATE.mainIsFullDps == true,
		fullDpsSkills = fullDpsSkills,
		skillGroups = dedupSkills,
		main = STATE.baseMain,
		secondary = STATE.baseSec,
		calcConfig = calcConfig,
		attributes = attributes,
		gear = gear,
	}
end

function APP_LoadBuild(reqPath, outPath)
	local req = assert(dkjson.decode(readFile(reqPath)))
	STATE.sourceType = "xml"
	STATE.sourceLabel = req.sourceLabel or ""
	STATE.sourcePath = req.sourcePath
	STATE.enemyLevel = req.enemyLevel or 0

	reloadRawBuild()
	if req.league and req.league ~= "" then STATE.league = req.league end

	local skillList, mainEntry, secEntry = getSkillListAndMatch(req.mainSkillName, req.secondarySkillName)
	STATE.mainSkillEntry = mainEntry
	STATE.secSkillEntry = secEntry
	STATE.mainIsFullDps = mainEntry.isFullDps == true
	STATE.secIsFullDps = secEntry.isFullDps == true
	STATE.mainSkillIdx = mainEntry.index > 0 and mainEntry.index or ((STATE.fullDpsRefSkill and STATE.fullDpsRefSkill.index) or 1)
	STATE.secSkillIdx = secEntry.index > 0 and secEntry.index or STATE.mainSkillIdx
	local snap = captureSnapshot(skillList)
	writeFile(outPath, dkjson.encode(snap))
end

local function naturalMaxSockets(item)
	if not item or not item.base then return 0 end
	local bType = item.base.type or ""
	if bType == "Quiver" or bType == "Amulet" or bType == "Ring" or bType == "Belt"
		or bType == "Flask" or bType == "Charm" or bType == "Jewel" then
		return 0
	end
	if bType == "Body Armour" then return 2 end
	if bType == "Bow" or bType == "Crossbow" or bType == "Staff"
		or bType == "Quarterstaff" or bType == "Warstaff" then
		return 2
	end
	if item.base.weapon then
		local info = data and data.weaponTypeInfo and data.weaponTypeInfo[bType]
		if info and info.oneHand then return 1 end
		if info and not info.oneHand then return 2 end
		return 1
	end
	if item.base.armour or bType == "Wand" or bType == "Sceptre" or bType == "Focus"
		or bType == "Shield" or bType == "Buckler" or bType == "Targe"
		or bType == "Tower Shield" or bType == "Crest Shield"
		or bType == "Helmet" or bType == "Gloves" or bType == "Boots" then
		return 1
	end
	return 0
end

local function qualityCurrencyInfo(item)
	if not item or not item.base then return nil, nil end
	local bType = item.base.type or ""
	if bType == "Wand" or bType == "Staff" or bType == "Sceptre" then
		return "etcher", "Arcanist's Etcher"
	end
	if item.base.weapon then
		return "whetstone", "Blacksmith's Whetstone"
	end
	if item.base.armour then
		return "scrap", "Armourer's Scrap"
	end
	return nil, nil
end

local function craftWeights(slotName, preset, categoryLabel)
	if preset == "dps" then return 2.5, 1.5, 0.25, 0.15, 0.15 end
	if preset == "tank" then return 0.4, 0.2, 1.8, 1.2, 0.8 end
	if preset == "resists" then return 0.5, 0.2, 1.0, 0.6, 1.8 end
	if categoryLabel == "Shield" or categoryLabel == "Buckler" then
		return 0.4, 0.2, 1.3, 0.9, 1.0
	end
	if slotName == "Weapon 1" or slotName == "Weapon 2" or slotName == "Weapon 1 Swap" or slotName == "Weapon 2 Swap" then
		return 1.6, 1.3, 0.25, 0.1, 0.15
	end
	if slotName == "Gloves" or slotName == "Amulet" or slotName == "Ring 1" or slotName == "Ring 2" then
		return 1.2, 0.6, 0.9, 0.5, 0.65
	end
	return 0.5, 0.2, 1.2, 0.8, 0.9
end

local function defenseFocusBonus(m, preset, defenseFocus)
	if not defenseFocus or defenseFocus == "" or not m then return 0 end
	local function sig(pctVal, diffVal)
		if pctVal and pctVal ~= 0 then
			return math.max(-80, math.min(120, pctVal))
		end
		return math.max(-40, math.min(80, (diffVal or 0) / 8.0))
	end
	local w = (preset == "tank") and 0.85 or ((preset == "dps") and 0.20 or 0.55)
	if defenseFocus == "armour" then return sig(m.armourPct, m.armourDiff) * w end
	if defenseFocus == "evasion" then return sig(m.evasionPct, m.evasionDiff) * w end
	if defenseFocus == "es" then return sig(m.esPct, m.esDiff) * w end
	if defenseFocus == "ar_ev" then return ((sig(m.armourPct, m.armourDiff) + sig(m.evasionPct, m.evasionDiff)) * 0.5) * w end
	if defenseFocus == "ev_es" then return ((sig(m.evasionPct, m.evasionDiff) + sig(m.esPct, m.esDiff)) * 0.5) * w end
	if defenseFocus == "ar_es" then return ((sig(m.armourPct, m.armourDiff) + sig(m.esPct, m.esDiff)) * 0.5) * w end
	return 0
end

local function scoreCraftMetrics(m, slotName, preset, categoryLabel, allowAttrRespec, defenseFocus)
	local wDps, wSec, wEhp, wLife, wRes = craftWeights(slotName, preset, categoryLabel)
	if defenseFocus == "es" and preset ~= "dps" then
		wLife = wLife * 0.35
	end
	local core = m.mainDpsPct * wDps + m.secDpsPct * wSec + m.ehpPct * wEhp + m.lifePct * wLife + m.totalEleResDiff * wRes + defenseFocusBonus(m, preset, defenseFocus)
	if allowAttrRespec then return core end
	local bonus = m.usable and 500 or 0
	local adj = 0
	if m.attrDeficitDelta > 0 then
		adj = -m.attrDeficitDelta * 3.0
	elseif m.attrDeficitDelta < 0 then
		adj = (-m.attrDeficitDelta) * (preset == "dps" and 0.6 or 1.2)
	end
	return bonus + core + adj
end

local function buildCraftedItem(rawStr, targetQuality, curQuality, targetSockets, runeList)
	local ok, cObj = pcall(function()
		local it = new("Item"):Item(rawStr)
		if targetQuality and targetQuality > (curQuality or 0) then
			it.quality = targetQuality
		end
		if runeList ~= nil and targetSockets and targetSockets > 0 then
			it.itemSocketCount = targetSockets
			it.runes = {}
			for i = 1, targetSockets do
				it.runes[i] = runeList[i] or "None"
			end
			it:UpdateRunes()
		end
		it:BuildAndParseRaw()
		return it
	end)
	if ok and cObj and cObj.base then
		return cObj
	end
	return nil
end

local function formatCraftSteps(steps)
	local parts = {}
	for _, st in ipairs(steps) do
		table.insert(parts, tostring(st.count) .. "x " .. st.item)
	end
	return table.concat(parts, " + ")
end

local function computeEvalMetrics(om, os, slotName, ws, secBase, hasSec, secIsFullDps)
	local effSecFull = (secIsFullDps ~= nil) and secIsFullDps or STATE.secIsFullDps
	local mainDpsVal = effectiveDps(om, STATE.mainIsFullDps)
	local baseMainDpsVal = effectiveDps(STATE.baseMain, STATE.mainIsFullDps)
	local secDps = os and effectiveDps(os, effSecFull) or effectiveDps(secBase, effSecFull)
	local secDpsPct = os and pct(secDps, effectiveDps(secBase, effSecFull)) or 0
	local useSecStats = (ws ~= nil and STATE.mainSkillWs ~= ws and hasSec and os ~= nil)
	local statOut = useSecStats and os or om
	local statBase = useSecStats and secBase or STATE.baseMain

	local usable = isCompatibleWithBase(statOut, statBase)
	local bDefStr, bDefDex, bDefInt = attrDeficit(statBase)
	local nDefStr, nDefDex, nDefInt = attrDeficit(statOut)
	local attrDeficitDelta = (nDefStr + nDefDex + nDefInt) - (bDefStr + bDefDex + bDefInt)
	local fireDiff = (statOut.FireResist or 0) - statBase.fireResist
	local coldDiff = (statOut.ColdResist or 0) - statBase.coldResist
	local lightDiff = (statOut.LightningResist or 0) - statBase.lightningResist

	return {
		usable = usable,
		reqIssue = not usable and string.format("Str %d/%d Dex %d/%d Int %d/%d",
			statOut.Str or 0, statOut.ReqStr or 0, statOut.Dex or 0, statOut.ReqDex or 0, statOut.Int or 0, statOut.ReqInt or 0) or nil,
		mainDps = mainDpsVal,
		mainDpsPct = pct(mainDpsVal, baseMainDpsVal),
		secDps = secDps,
		secDpsPct = secDpsPct,
		hitDps = statOut.TotalDPS or 0,
		dotDps = statOut.TotalDotDPS or statOut.TotalDot or 0,
		averageDamage = statOut.AverageDamage or 0,
		speed = statOut.Speed or 0,
		hitChance = statOut.HitChance or 0,
		critChance = statOut.CritChance or 0,
		critMultiplier = (statOut.CritMultiplier or 1) * 100,
		ehp = statOut.TotalEHP or 0,
		ehpPct = pct(statOut.TotalEHP or 0, statBase.totalEHP),
		life = statOut.Life or 0,
		lifeDiff = (statOut.Life or 0) - statBase.life,
		lifePct = pct(statOut.Life or 0, statBase.life),
		armour = statOut.Armour or 0,
		armourDiff = (statOut.Armour or 0) - (statBase.armour or 0),
		armourPct = pct(statOut.Armour or 0, statBase.armour or 0),
		evasion = statOut.Evasion or 0,
		evasionDiff = (statOut.Evasion or 0) - (statBase.evasion or 0),
		evasionPct = pct(statOut.Evasion or 0, statBase.evasion or 0),
		energyShield = statOut.EnergyShield or 0,
		esDiff = (statOut.EnergyShield or 0) - (statBase.energyShield or 0),
		esPct = pct(statOut.EnergyShield or 0, statBase.energyShield or 0),
		fireResDiff = fireDiff,
		coldResDiff = coldDiff,
		lightResDiff = lightDiff,
		totalEleResDiff = fireDiff + coldDiff + lightDiff,
		newFireRes = statOut.FireResist or 0,
		newColdRes = statOut.ColdResist or 0,
		newLightRes = statOut.LightningResist or 0,
		strDiff = (statOut.Str or 0) - (statBase.str or 0),
		dexDiff = (statOut.Dex or 0) - (statBase.dex or 0),
		intDiff = (statOut.Int or 0) - (statBase.int or 0),
		attrDeficitDelta = attrDeficitDelta,
	}
end

function APP_EvaluateSlot(reqPath, outPath)
	local req = assert(dkjson.decode(readFile(reqPath)))
	local slotName = req.slot
	local categoryLabel = req.categoryLabel or ""
	local candidates = req.candidates or {}
	local crafting = req.crafting or {}
	local craftEnabled = crafting.enabled == true
	local allowArtificer = crafting.allowArtificer ~= false
	local allowRunes = crafting.allowRunes ~= false
	local allowSoulCores = crafting.allowSoulCores ~= false
	local allowQuality = crafting.allowQuality ~= false
	local allowVaalSocket = crafting.allowVaalSocket == true
	local maxSlotBudgetEx = tonumber(crafting.maxSlotBudgetEx) or 0
	local preset = crafting.preset or "balanced"
	local allowAttrRespec = crafting.allowAttrRespec == true
	local defenseFocus = crafting.defenseFocus or ""
	local curPrices = crafting.currencyPricesEx or {}
	local allAugments = crafting.augments or {}
	local artPriceEx = tonumber(curPrices.artificers) or 1.0
	local vaalPriceEx = tonumber(curPrices.vaal) or 6.0

	local ws = slotWeaponSet(slotName)
	local secEntry = STATE.secSkillEntry
	local secIsFullDps = STATE.secIsFullDps
	local secBase = STATE.baseSec
	local secWs = STATE.secSkillWs
	if ws ~= nil and STATE.mainSkillWs ~= ws and secWs ~= ws and STATE.setBestSkillEntry[ws] then
		secEntry = STATE.setBestSkillEntry[ws]
		secIsFullDps = secEntry.isFullDps == true
		secBase = STATE.setBestBase[ws] or STATE.baseSec
		secWs = ws
	end

	selectSkillEntry(STATE.mainSkillEntry)
	build.buildFlag = true
	runCallback("OnFrame")
	local calcMain = build.calcsTab:GetMiscCalculator()

	local parsed = {}
	for _, cand in ipairs(candidates) do
		local ok, itemObj = pcall(function()
			return new("Item"):Item(cand.itemString)
		end)
		if ok and itemObj and itemObj.base then
			local outMain = calcMain({ repSlotName = slotName, repItem = itemObj }, STATE.mainIsFullDps)
			table.insert(parsed, { cand = cand, itemObj = itemObj, outMain = outMain })
		end
	end

	local calcSec = nil
	local outSecList = {}
	if not sameSkillEntry(secEntry, STATE.mainSkillEntry) then
		selectSkillEntry(secEntry)
		build.buildFlag = true
		runCallback("OnFrame")
		calcSec = build.calcsTab:GetMiscCalculator()
		for i, p in ipairs(parsed) do
			outSecList[i] = calcSec({ repSlotName = slotName, repItem = p.itemObj }, secIsFullDps)
		end
	end

	-- Re-acquire calcMain if we switched mainSocketGroup to secEntry for crafting probes
	if calcSec ~= nil then
		selectSkillEntry(STATE.mainSkillEntry)
		build.buildFlag = true
		runCallback("OnFrame")
		calcMain = build.calcsTab:GetMiscCalculator()
	end

	-- Stage 1: Probe all applicable Runes/Soul Cores once per slot and keep a diverse top shortlist
	local shortlist = {}
	local canAugment = craftEnabled and (allowRunes or allowSoulCores) and #allAugments > 0 and maxSlotBudgetEx > 0
	if canAugment and data and data.itemMods and data.itemMods.Runes then
		local sampleEntry = nil
		for _, p in ipairs(parsed) do
			if naturalMaxSockets(p.itemObj) > 0 and not p.itemObj.corrupted and p.itemObj.rarity ~= "UNIQUE" then
				sampleEntry = p
				break
			end
		end
		if not sampleEntry then
			for _, p in ipairs(parsed) do
				if naturalMaxSockets(p.itemObj) > 0 then sampleEntry = p; break end
			end
		end
		if sampleEntry then
			local sObj = sampleEntry.itemObj
			local baseType, specificType = sObj:GetSocketedAugmentTypes()
			local baseM = computeEvalMetrics(sampleEntry.outMain, outSecList[1] or sampleEntry.outMain, slotName, ws, secBase, calcSec ~= nil, secIsFullDps)
			local hasAttrDeficit = (baseM.usable == false)

			-- Build clean baseline clone with 1 empty socket for fair incremental delta probing
			local probeBase = buildCraftedItem(sampleEntry.cand.itemString, sObj.quality or 0, sObj.quality or 0, 1, { "None" })
			if probeBase then
				local pBaseOut = calcMain({ repSlotName = slotName, repItem = probeBase }, STATE.mainIsFullDps)
				local pBaseM = computeEvalMetrics(pBaseOut, nil, slotName, ws, secBase, false, secIsFullDps)
				local pBaseScore = scoreCraftMetrics(pBaseM, slotName, preset, categoryLabel, allowAttrRespec, defenseFocus)
				local pBaseDefBonus = defenseFocusBonus(pBaseM, preset, defenseFocus)
				local probed = {}
				for _, aug in ipairs(allAugments) do
					local priceEx = tonumber(aug.priceEx) or 0
					if priceEx > 0 and priceEx <= maxSlotBudgetEx then
						local modTbl = data.itemMods.Runes[aug.name]
						local entry = modTbl and ((specificType and modTbl[specificType]) or (baseType and modTbl[baseType])) or nil
						if entry then
							local isCore = (entry.type == "SoulCore") or (aug.isSoulCore == true)
							local typeOk = (isCore and allowSoulCores) or (not isCore and allowRunes)
							local lvOk = (not entry.levelReq) or (entry.levelReq <= STATE.level)
							if typeOk and lvOk then
								local pObj = buildCraftedItem(sampleEntry.cand.itemString, sObj.quality or 0, sObj.quality or 0, 1, { aug.name })
								if pObj then
									local om = calcMain({ repSlotName = slotName, repItem = pObj }, STATE.mainIsFullDps)
									local m = computeEvalMetrics(om, nil, slotName, ws, secBase, false, secIsFullDps)
									local sc = scoreCraftMetrics(m, slotName, preset, categoryLabel, allowAttrRespec, defenseFocus) - pBaseScore
									local dDps = m.mainDpsPct - pBaseM.mainDpsPct
									local dDef = (m.ehpPct - pBaseM.ehpPct) + (m.totalEleResDiff - pBaseM.totalEleResDiff) + (defenseFocusBonus(m, preset, defenseFocus) - pBaseDefBonus)
									local dAttr = pBaseM.attrDeficitDelta - m.attrDeficitDelta
									if sc > 0.05 or dDps > 0.05 or dDef > 0.5 or dAttr > 0.5 then
										table.insert(probed, {
											name = aug.name,
											priceEx = priceEx,
											isSoulCore = isCore,
											limit = tonumber(entry.limit) or 0,
											canUnique = entry.canSocketInUniqueItems ~= false,
											canCorrupted = entry.canSocketInCorruptedSanctified ~= false,
											score = sc,
											dDps = dDps,
											dDef = dDef,
											dAttr = dAttr,
											value = sc / math.max(0.25, priceEx),
										})
									end
								end
							end
						end
					end
				end

				local added = {}
				local function takeTop(list, cmp, n)
					table.sort(list, cmp)
					local got = 0
					for _, x in ipairs(list) do
						if not added[x.name] then
							added[x.name] = true
							table.insert(shortlist, x)
							got = got + 1
							if got >= n or #shortlist >= 14 then return end
						end
					end
				end

				takeTop(probed, function(a, b) return a.score > b.score end, 6)
				takeTop(probed, function(a, b) return a.dDps > b.dDps end, 3)
				takeTop(probed, function(a, b) return a.dDef > b.dDef end, 3)
				takeTop(probed, function(a, b) return a.value > b.value end, 3)
				if hasAttrDeficit then
					takeTop(probed, function(a, b) return a.dAttr > b.dAttr end, 2)
				end
				-- Keep shortlist ordered by score for deterministic fill pairing
				table.sort(shortlist, function(a, b) return a.score > b.score end)
			end
		end
	end

	-- Stage 2: Evaluate base + affordable craft variations per candidate item
	local out = {}
	for i, p in ipairs(parsed) do
		local c = p.cand
		local itemObj = p.itemObj
		local omBase = p.outMain
		local osBase = outSecList[i] or omBase
		local baseM = computeEvalMetrics(omBase, osBase, slotName, ws, secBase, calcSec ~= nil, secIsFullDps)
		local baseFastM = computeEvalMetrics(omBase, nil, slotName, ws, secBase, false, secIsFullDps)
		local baseFastScore = scoreCraftMetrics(baseFastM, slotName, preset, categoryLabel, allowAttrRespec, defenseFocus)

		local bestDetScore = baseFastScore
		local bestDetPlan = nil
		local bestRngScore = -1e18
		local bestRngPlan = nil

		local natMax = naturalMaxSockets(itemObj)
		local itemPriceEx = tonumber(c.priceEx) or 0
		local canTryCraft = craftEnabled and natMax > 0 and itemPriceEx >= 0 and maxSlotBudgetEx > 0 and itemPriceEx < maxSlotBudgetEx
		if canTryCraft then
			local curSockets = math.max(itemObj.itemSocketCount or 0, tonumber(c.sockets) or 0)
			local curQuality = itemObj.quality or 0
			local isCorrupted = itemObj.corrupted == true
			local isUnique = itemObj.rarity == "UNIQUE"
			local qKey, qLabel = qualityCurrencyInfo(itemObj)
			local qUnitEx = qKey and (tonumber(curPrices[qKey]) or 0) or 0

			local qualityOptions = { { targetQ = curQuality, costEx = 0, step = nil } }
			if allowQuality and not isCorrupted and qKey ~= nil and qUnitEx > 0 and curQuality < 20 then
				local qCount = 20 - curQuality
				local qCost = qCount * qUnitEx
				if itemPriceEx + qCost <= maxSlotBudgetEx + 0.001 then
					table.insert(qualityOptions, {
						targetQ = 20,
						costEx = qCost,
						step = { item = qLabel, count = qCount, unitPriceEx = qUnitEx, totalPriceEx = qCost }
					})
				end
			end

			local socketOptions = {}
			if curSockets > 0 then
				table.insert(socketOptions, { sockets = curSockets, costEx = 0, steps = {}, isRng = false })
			end
			if allowArtificer and not isCorrupted and curSockets < natMax then
				local needArt = natMax - curSockets
				local aCost = needArt * artPriceEx
				if itemPriceEx + aCost <= maxSlotBudgetEx + 0.001 then
					table.insert(socketOptions, {
						sockets = natMax,
						costEx = aCost,
						steps = { { item = "Artificer's Orb", count = needArt, unitPriceEx = artPriceEx, totalPriceEx = aCost } },
						isRng = false
					})
				end
			end
			if allowVaalSocket and not isCorrupted then
				local needArt = math.max(0, natMax - curSockets)
				local aCost = needArt * artPriceEx
				local totalOrbCost = aCost + vaalPriceEx
				if itemPriceEx + totalOrbCost <= maxSlotBudgetEx + 0.001 then
					local steps = {}
					if needArt > 0 then
						table.insert(steps, { item = "Artificer's Orb", count = needArt, unitPriceEx = artPriceEx, totalPriceEx = aCost })
					end
					table.insert(steps, { item = "Vaal Orb (RNG)", count = 1, unitPriceEx = vaalPriceEx, totalPriceEx = vaalPriceEx })
					table.insert(socketOptions, {
						sockets = natMax + 1,
						costEx = totalOrbCost,
						steps = steps,
						isRng = true
					})
				end
			end

			local isSet2Slot = (ws ~= nil and STATE.mainSkillWs ~= ws and calcSec ~= nil)
			local function evalPlan(targetQ, targetSockets, runeList, steps, craftCostEx, isRng)
				local cObj = buildCraftedItem(c.itemString, targetQ, curQuality, targetSockets, runeList)
				if not cObj then return end
				local om = calcMain({ repSlotName = slotName, repItem = cObj }, STATE.mainIsFullDps)
				local os = isSet2Slot and nil or om
				local m = computeEvalMetrics(om, os, slotName, ws, secBase, false, secIsFullDps)
				local sc = scoreCraftMetrics(m, slotName, preset, categoryLabel, allowAttrRespec, defenseFocus)
				local plan = {
					cObj = cObj,
					om = om,
					metrics = m,
					craftedItemString = cObj.raw or c.itemString,
					craftSteps = steps,
					craftSummary = formatCraftSteps(steps),
					craftCostEx = craftCostEx,
					craftIsRng = isRng,
				}
				if isRng then
					if sc > bestRngScore then
						bestRngScore = sc
						bestRngPlan = plan
					end
				else
					if sc > bestDetScore then
						bestDetScore = sc
						bestDetPlan = plan
					end
				end
			end

			-- 1) Quality-only plan (keep existing sockets/runes)
			if #qualityOptions > 1 then
				local qo = qualityOptions[2]
				evalPlan(qo.targetQ, curSockets, nil, { qo.step }, qo.costEx, false)
			end

			-- 2) Socket + Augment (+ optional Quality) plans
			if #shortlist > 0 then
				local availBudgetForAug = function(orbCost)
					return (maxSlotBudgetEx - itemPriceEx - orbCost) + 0.001
				end

				for _, so in ipairs(socketOptions) do
					for _, qo in ipairs(qualityOptions) do
						local orbCost = so.costEx + qo.costEx
						local rem = availBudgetForAug(orbCost)
						if rem > 0 then
							local baseSteps = {}
							for _, st in ipairs(so.steps) do table.insert(baseSteps, st) end
							if qo.step then table.insert(baseSteps, qo.step) end

							-- Fast filter of shortlist compatible with this item's rarity/corruption
							local compat = {}
							for _, aug in ipairs(shortlist) do
								if (not isUnique or aug.canUnique) and (not isCorrupted or aug.canCorrupted) and aug.priceEx <= rem then
									table.insert(compat, aug)
								end
							end
							-- Pick up to top 8 augments for multi-socket candidate evaluation to keep speed crisp
							local tryCount = math.min(#compat, 8)
							local bestFill = nil
							for _, aug in ipairs(compat) do
								if aug.limit ~= 1 then bestFill = aug; break end
							end

							for ai = 1, tryCount do
								local aug = compat[ai]
								local runeList = {}
								local augCounts = {}
								local runeCost = 0
								local okFill = true

								if aug.limit == 1 and so.sockets > 1 then
									runeList[1] = aug.name
									augCounts[aug.name] = 1
									runeCost = aug.priceEx
									if bestFill and bestFill.name ~= aug.name then
										for si = 2, so.sockets do
											runeList[si] = bestFill.name
											augCounts[bestFill.name] = (augCounts[bestFill.name] or 0) + 1
											runeCost = runeCost + bestFill.priceEx
										end
									else
										okFill = false
									end
								else
									for si = 1, so.sockets do
										runeList[si] = aug.name
									end
									augCounts[aug.name] = so.sockets
									runeCost = aug.priceEx * so.sockets
								end

								if okFill and runeCost <= rem then
									local steps = {}
									for _, st in ipairs(baseSteps) do table.insert(steps, st) end
									for rName, cnt in pairs(augCounts) do
										local uPrice = (rName == aug.name) and aug.priceEx or bestFill.priceEx
										table.insert(steps, { item = rName, count = cnt, unitPriceEx = uPrice, totalPriceEx = uPrice * cnt })
									end
									evalPlan(qo.targetQ, so.sockets, runeList, steps, orbCost + runeCost, so.isRng)
								end
							end
						end
					end
				end
			end
		end

		local chosenPlan = nil
		if bestDetPlan and bestDetScore > baseFastScore + 0.5 then
			chosenPlan = bestDetPlan
		end
		if allowVaalSocket and bestRngPlan and bestRngScore > (chosenPlan and bestDetScore or baseFastScore) + 0.5 then
			chosenPlan = bestRngPlan
		end

		if chosenPlan and calcSec ~= nil then
			selectSkillEntry(secEntry)
			build.buildFlag = true
			runCallback("OnFrame")
			local freshCalcSec = build.calcsTab:GetMiscCalculator()
			local osFinal = freshCalcSec({ repSlotName = slotName, repItem = chosenPlan.cObj }, secIsFullDps)
			chosenPlan.metrics = computeEvalMetrics(chosenPlan.om, osFinal, slotName, ws, secBase, true, secIsFullDps)
			selectSkillEntry(STATE.mainSkillEntry)
			build.buildFlag = true
			runCallback("OnFrame")
			calcMain = build.calcsTab:GetMiscCalculator()
		end

		local m = chosenPlan and chosenPlan.metrics or baseM
		table.insert(out, {
			id = c.id,
			slot = slotName,
			usable = m.usable,
			reqIssue = m.reqIssue,
			mainDps = m.mainDps,
			mainDpsPct = m.mainDpsPct,
			baseMainDpsPct = baseM.mainDpsPct,
			secDps = m.secDps,
			secDpsPct = m.secDpsPct,
			hitDps = m.hitDps,
			dotDps = m.dotDps,
			averageDamage = m.averageDamage,
			speed = m.speed,
			hitChance = m.hitChance,
			critChance = m.critChance,
			critMultiplier = m.critMultiplier,
			ehp = m.ehp,
			ehpPct = m.ehpPct,
			life = m.life,
			lifeDiff = m.lifeDiff,
			lifePct = m.lifePct,
			armour = m.armour,
			armourDiff = m.armourDiff,
			armourPct = m.armourPct,
			evasion = m.evasion,
			evasionDiff = m.evasionDiff,
			evasionPct = m.evasionPct,
			energyShield = m.energyShield,
			esDiff = m.esDiff,
			esPct = m.esPct,
			fireResDiff = m.fireResDiff,
			coldResDiff = m.coldResDiff,
			lightResDiff = m.lightResDiff,
			totalEleResDiff = m.totalEleResDiff,
			newFireRes = m.newFireRes,
			newColdRes = m.newColdRes,
			newLightRes = m.newLightRes,
			strDiff = m.strDiff,
			dexDiff = m.dexDiff,
			intDiff = m.intDiff,
			attrDeficitDelta = m.attrDeficitDelta,
			craftedItemString = chosenPlan and chosenPlan.craftedItemString or nil,
			craftSummary = chosenPlan and chosenPlan.craftSummary or nil,
			craftSteps = chosenPlan and chosenPlan.craftSteps or {},
			craftCostEx = chosenPlan and chosenPlan.craftCostEx or 0,
			craftIsRng = chosenPlan and chosenPlan.craftIsRng or false,
		})
	end

	writeFile(outPath, dkjson.encode(out))
end

function APP_SimulateCombos(reqPath, outPath)
	local req = assert(dkjson.decode(readFile(reqPath)))
	local combos = req.combos or {}
	local results = {}

	for _, combo in ipairs(combos) do
		reloadRawBuild()
		local picks = combo.items or {}
		local allSet2 = (#picks > 0)
		for _, p in ipairs(picks) do
			if slotWeaponSet(p.slot) ~= 2 then
				allSet2 = false
			end
			local ok, obj = pcall(function()
				return new("Item"):Item(p.itemString)
			end)
			if ok and obj and obj.base and build.itemsTab.slots[p.slot] then
				local targetSlot = build.itemsTab.slots[p.slot]
				build.itemsTab:AddItem(obj, true)
				targetSlot:SetSelItemId(obj.id)
				if targetSlot.nodeId and build.spec and build.spec.jewels then
					build.spec.jewels[targetSlot.nodeId] = obj.id
				end
			end
		end

		-- Run one frame after equipping combo items so socketGroupList / displaySkillList reflect any changed item-granted skills.
		build.buildFlag = true
		runCallback("OnFrame")

		selectSkillEntry(STATE.mainSkillEntry)
		build.buildFlag = true
		runCallback("OnFrame")
		local oMain = extractMetrics(build.calcsTab.mainOutput, STATE.mainIsFullDps)

		selectSkillEntry(STATE.secSkillEntry)
		build.buildFlag = true
		runCallback("OnFrame")
		local oSec = extractMetrics(build.calcsTab.mainOutput, STATE.secIsFullDps)

		local usable = isCompatibleWithBase(oMain, STATE.baseMain) and isCompatibleWithBase(oSec, STATE.baseSec)
		local useSecDef = allSet2 and STATE.mainSkillWs == 1 and STATE.secSkillWs == 2
		local defOut = useSecDef and oSec or oMain
		local defBase = useSecDef and STATE.baseSec or STATE.baseMain

		table.insert(results, {
			label = combo.label,
			usable = usable,
			main = oMain,
			secondary = oSec,
			mainDpsPct = pct(effectiveDps(oMain, STATE.mainIsFullDps), effectiveDps(STATE.baseMain, STATE.mainIsFullDps)),
			secDpsPct = pct(effectiveDps(oSec, STATE.secIsFullDps), effectiveDps(STATE.baseSec, STATE.secIsFullDps)),
			ehpPct = pct(defOut.totalEHP, defBase.totalEHP),
			lifeDiff = defOut.life - defBase.life,
			lifePct = pct(defOut.life, defBase.life),
			fireResDiff = defOut.fireResist - defBase.fireResist,
			coldResDiff = defOut.coldResist - defBase.coldResist,
			lightResDiff = defOut.lightningResist - defBase.lightningResist,
		})
	end

	reloadRawBuild()
	writeFile(outPath, dkjson.encode(results))
end
