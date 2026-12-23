-- ForeverRaidAudit: Live In-Game Raid Consume & Hygiene Dashboard
-- Synced automatically by WowForeverRaidAudit.exe on every pull (refreshes on /reload)

local ADDON_NAME = "ForeverRaidAudit"
local CLASS_RGB = {
    Druid   = { 1.00, 0.49, 0.04 },
    Hunter  = { 0.67, 0.83, 0.45 },
    Mage    = { 0.41, 0.80, 0.94 },
    Paladin = { 0.96, 0.55, 0.73 },
    Priest  = { 0.96, 0.96, 0.96 },
    Rogue   = { 1.00, 0.96, 0.41 },
    Shaman  = { 0.25, 0.61, 1.00 },
    Warlock = { 0.64, 0.57, 0.91 },
    Warrior = { 0.84, 0.69, 0.51 },
}

local function GradeColor(grade)
    if not grade then return 0.8, 0.8, 0.8 end
    local c = string.sub(grade, 1, 1)
    if c == "A" then return 0.41, 0.85, 0.57 end
    if c == "B" then return 0.96, 0.78, 0.32 end
    if c == "C" then return 0.96, 0.68, 0.30 end
    return 0.96, 0.40, 0.40
end

local function SetSolidBg(frame, r, g, b, a)
    local tex = frame:CreateTexture(nil, "BACKGROUND")
    tex:SetAllPoints(frame)
    tex:SetColorTexture(r, g, b, a or 1)
    return tex
end

local function AddBorder(frame, r, g, b, a)
    local t = frame:CreateTexture(nil, "BORDER")
    t:SetColorTexture(r, g, b, a or 1)
    t:SetPoint("TOPLEFT", 0, 0); t:SetPoint("TOPRIGHT", 0, 0); t:SetHeight(1)
    local bt = frame:CreateTexture(nil, "BORDER")
    bt:SetColorTexture(r, g, b, a or 1)
    bt:SetPoint("BOTTOMLEFT", 0, 0); bt:SetPoint("BOTTOMRIGHT", 0, 0); bt:SetHeight(1)
    local l = frame:CreateTexture(nil, "BORDER")
    l:SetColorTexture(r, g, b, a or 1)
    l:SetPoint("TOPLEFT", 0, 0); l:SetPoint("BOTTOMLEFT", 0, 0); l:SetWidth(1)
    local rt = frame:CreateTexture(nil, "BORDER")
    rt:SetColorTexture(r, g, b, a or 1)
    rt:SetPoint("TOPRIGHT", 0, 0); rt:SetPoint("BOTTOMRIGHT", 0, 0); rt:SetWidth(1)
end

local function MakeButton(parent, text, w, h)
    local btn = CreateFrame("Button", nil, parent)
    btn:SetSize(w, h)
    btn.bg = SetSolidBg(btn, 0.18, 0.20, 0.26, 1)
    AddBorder(btn, 0.30, 0.33, 0.42, 1)
    btn.label = btn:CreateFontString(nil, "OVERLAY", "GameFontNormalSmall")
    btn.label:SetPoint("CENTER", 0, 0)
    btn.label:SetText(text)
    btn.label:SetTextColor(0.93, 0.94, 0.97)
    btn:SetScript("OnEnter", function(self) self.bg:SetColorTexture(0.25, 0.29, 0.38, 1) end)
    btn:SetScript("OnLeave", function(self)
        if self.isActive then self.bg:SetColorTexture(0.20, 0.44, 0.62, 1)
        else self.bg:SetColorTexture(0.18, 0.20, 0.26, 1) end
    end)
    return btn
end

local mainFrame, contentFrame, scrollFrame
local tabSpendBtn, tabHygieneBtn
local headerMeta, summaryText, roleText
local rowFrames = {}
local activeTab = "spend"
local miniBtn

local function ShowRaiderTooltip(self, r)
    GameTooltip:SetOwner(self, "ANCHOR_RIGHT")
    local cr = CLASS_RGB[r.cls] or { 0.94, 0.78, 0.32 }
    GameTooltip:AddDoubleLine(r.name or "Unknown", string.format("%s (%s)", r.cls or "?", r.role or "?"), cr[1], cr[2], cr[3], 0.75, 0.78, 0.85)
    local gr, gg, gb = GradeColor(r.grade)
    GameTooltip:AddDoubleLine(
        string.format("Spend: %.1fg (%.1fg/pull)", r.totalG or 0, r.perPullG or 0),
        string.format("Main Grade: %s", r.grade or "—"),
        0.96, 0.78, 0.32, gr, gg, gb
    )
    GameTooltip:AddLine(string.format("Pulls: %d (%d Main%s)  |  No-Flask: %d  |  Pots: %d  |  Deaths: %d (%d 1st / %d no-def)",
        r.pulls or 0, r.mainPulls or 0, (r.flexPulls and r.flexPulls > 0) and (" + " .. r.flexPulls .. " Flex") or "",
        r.unflasked or 0, r.pots or 0, r.deaths or 0, r.firstDth or 0, r.noDefDth or 0), 0.72, 0.76, 0.84)

    if r.consumes and #r.consumes > 0 then
        GameTooltip:AddLine(" ")
        GameTooltip:AddLine("Consumes Used:", 0.96, 0.78, 0.32)
        for i = 1, #r.consumes do
            local c = r.consumes[i]
            GameTooltip:AddDoubleLine(string.format("  %dx %s", c.q or 0, c.n or "?"), string.format("%.1fg", c.g or 0), 0.92, 0.94, 0.98, 0.96, 0.78, 0.32)
        end
    end

    if (r.missEnch and r.missEnch ~= "None") or (r.badGear and r.badGear ~= "None") then
        GameTooltip:AddLine(" ")
        GameTooltip:AddLine("Main Spec Flags:", 0.96, 0.45, 0.45)
        if r.missEnch and r.missEnch ~= "None" then
            GameTooltip:AddLine("  Missing Enchants: " .. r.missEnch, 0.96, 0.72, 0.32, true)
        end
        if r.badGear and r.badGear ~= "None" then
            GameTooltip:AddLine("  Bad Gear/Trinkets: " .. r.badGear, 0.96, 0.40, 0.40, true)
        end
    end

    if r.gearFlags and #r.gearFlags > 0 then
        GameTooltip:AddLine(" ")
        GameTooltip:AddLine("Flagged / Unenchanted Slots:", 0.96, 0.78, 0.32)
        for i = 1, #r.gearFlags do
            local g = r.gearFlags[i]
            local fr, fg, fb = 0.96, 0.72, 0.32
            if g.sev == 2 then fr, fg, fb = 0.96, 0.40, 0.40 end
            GameTooltip:AddDoubleLine("  " .. (g.slot or "?") .. ": " .. (g.item or "?"), g.msg or "", 0.92, 0.94, 0.98, fr, fg, fb)
        end
    end

    if r.flexSummary and r.flexSummary ~= "" and r.flexSummary ~= "-" then
        GameTooltip:AddLine(" ")
        GameTooltip:AddLine("Flex / Offspec (Separate from Grade):", 0.41, 0.80, 0.94)
        GameTooltip:AddLine("  " .. r.flexSummary, 0.80, 0.88, 0.96, true)
    end

    GameTooltip:AddLine(" ")
    GameTooltip:AddLine("Shift-Click row to copy 1-line summary into chat box", 0.55, 0.60, 0.70)
    GameTooltip:Show()
end

local function RenderTable()
    local data = ForeverRaidAudit_LiveData
    for i = 1, #rowFrames do rowFrames[i]:Hide() end

    if not data or not data.raiders or #data.raiders == 0 then
        headerMeta:SetText("No LiveData.lua synced yet — enable 'Live Watch' in WowForeverRaidAudit.exe, then /reload.")
        summaryText:SetText("Waiting for raid combat log data...")
        roleText:SetText("Tip: Make sure Advanced Combat Logging + /combatlog is active during raid.")
        return
    end

    headerMeta:SetText(string.format("%s  |  %d Pulls  |  Updated: %s  |  Pricing: %s",
        data.zone or "Raid", data.pulls or 0, data.updatedAt or "?", data.pricing or "Live"))

    if activeTab == "spend" then
        summaryText:SetText(string.format("|cfff0c34eGuild Total: %.1fg|r (%d Raiders)   |   Click 'Hygiene' tab for enchants & flags",
            data.guildTotalG or 0, #data.raiders))
        local rparts = {}
        if data.roles then
            for i = 1, #data.roles do
                local ro = data.roles[i]
                table.insert(rparts, string.format("%s (%d): %.1fg avg", ro.role, ro.count, ro.avg))
            end
        end
        roleText:SetText("Role Averages: " .. table.concat(rparts, "  |  "))
    else
        summaryText:SetText(string.format("|cfff56969Missing Core Ench:|r %d   |   |cfff56969Bad Gear Pulls:|r %d   |   |cfff56969No-Flask Pulls:|r %d   |   |cfff5b452Early No-Def Deaths:|r %d",
            data.missingCoreRaiders or 0, data.badGearPulls or 0, data.unflaskedPulls or 0, data.noDefDeaths or 0))
        roleText:SetText("Main Spec graded separately from Flex/Offspec (>=4 slot swap). Hover any row for full breakdown.")
    end

    -- Build sorted copy
    local list = {}
    for i = 1, #data.raiders do list[i] = data.raiders[i] end
    if activeTab == "spend" then
        table.sort(list, function(a, b) return (a.totalG or 0) > (b.totalG or 0) end)
    else
        table.sort(list, function(a, b)
            if (a.score or 0) ~= (b.score or 0) then return (a.score or 0) > (b.score or 0) end
            return (a.deaths or 0) > (b.deaths or 0)
        end)
    end

    local rowH = 22
    local y = 0

    -- Header row
    local hdr = rowFrames[0]
    if not hdr then
        hdr = CreateFrame("Frame", nil, contentFrame)
        hdr:SetHeight(22)
        SetSolidBg(hdr, 0.16, 0.18, 0.24, 1)
        hdr.cols = {}
        for c = 1, 7 do
            hdr.cols[c] = hdr:CreateFontString(nil, "OVERLAY", "GameFontNormalSmall")
            hdr.cols[c]:SetTextColor(0.95, 0.78, 0.32)
        end
        rowFrames[0] = hdr
    end
    hdr:ClearAllPoints()
    hdr:SetPoint("TOPLEFT", 0, 0)
    hdr:SetPoint("TOPRIGHT", 0, 0)
    hdr:Show()

    local colPos, colHdrs
    if activeTab == "spend" then
        colPos  = { 6, 32, 165, 295, 360, 415, 575 }
        colHdrs = { "#", "Raider", "Role", "Total", "g/P", "Flk / Elx / Pot / Msc", "Top Ticket Items" }
    else
        colPos  = { 6, 86, 215, 268, 312, 378, 595 }
        colHdrs = { "Grade", "Raider", "NoFlk", "Pots", "Dth(ND)", "Main Ench / Bad Gear", "Flex / Offspec" }
    end
    for c = 1, 7 do
        hdr.cols[c]:ClearAllPoints()
        hdr.cols[c]:SetPoint("LEFT", hdr, "LEFT", colPos[c], 0)
        hdr.cols[c]:SetText(colHdrs[c])
    end

    y = y - rowH

    for i = 1, #list do
        local r = list[i]
        local row = rowFrames[i]
        if not row then
            row = CreateFrame("Button", nil, contentFrame)
            row:SetHeight(rowH)
            row.bg = SetSolidBg(row, 0.11, 0.12, 0.16, 1)
            row.cols = {}
            for c = 1, 7 do
                row.cols[c] = row:CreateFontString(nil, "OVERLAY", "GameFontHighlightSmall")
                row.cols[c]:SetJustifyH("LEFT")
            end
            row:SetScript("OnEnter", function(self)
                self.bg:SetColorTexture(0.22, 0.27, 0.38, 1)
                if self.raider then ShowRaiderTooltip(self, self.raider) end
            end)
            row:SetScript("OnLeave", function(self)
                if self.alt then self.bg:SetColorTexture(0.13, 0.14, 0.19, 1)
                else self.bg:SetColorTexture(0.10, 0.11, 0.15, 1) end
                GameTooltip:Hide()
            end)
            row:SetScript("OnClick", function(self)
                if IsShiftKeyDown() and self.raider then
                    local x = self.raider
                    local txt = string.format("[RaidAudit] %s (%s): %.1fg (%dp) | Grade: %s | No-Flask: %d | Pots: %d | MissEnch: %s | BadGear: %s",
                        x.name or "?", x.cls or "?", x.totalG or 0, x.pulls or 0, x.grade or "?",
                        x.unflasked or 0, x.pots or 0, x.missEnch or "None", x.badGear or "None")
                    ChatFrame_OpenChat(txt)
                end
            end)
            rowFrames[i] = row
        end
        row.raider = r
        row.alt = (i % 2 == 0)
        if row.alt then row.bg:SetColorTexture(0.13, 0.14, 0.19, 1)
        else row.bg:SetColorTexture(0.10, 0.11, 0.15, 1) end
        row:ClearAllPoints()
        row:SetPoint("TOPLEFT", 0, y)
        row:SetPoint("TOPRIGHT", 0, y)
        row:Show()

        local cr = CLASS_RGB[r.cls] or { 0.92, 0.94, 0.98 }
        for c = 1, 7 do
            row.cols[c]:ClearAllPoints()
            row.cols[c]:SetPoint("LEFT", row, "LEFT", colPos[c], 0)
            row.cols[c]:SetTextColor(0.90, 0.92, 0.96)
        end

        if activeTab == "spend" then
            row.cols[1]:SetText(tostring(i))
            row.cols[2]:SetText(r.name or "?"); row.cols[2]:SetTextColor(cr[1], cr[2], cr[3])
            row.cols[3]:SetText(r.role or "?"); row.cols[3]:SetTextColor(0.68, 0.72, 0.80)
            row.cols[4]:SetText(string.format("%.1fg", r.totalG or 0)); row.cols[4]:SetTextColor(0.96, 0.78, 0.32)
            row.cols[5]:SetText(string.format("%.1fg", r.perPullG or 0))
            row.cols[6]:SetText(string.format("%.0fg / %.0fg / %.0fg / %.0fg", r.flaskG or 0, r.elixirG or 0, r.potG or 0, r.miscG or 0))
            row.cols[7]:SetText(string.sub(r.topItems or "", 1, 44)); row.cols[7]:SetTextColor(0.74, 0.78, 0.86)
        else
            local gr, gg, gb = GradeColor(r.grade)
            row.cols[1]:SetText(r.grade or "-"); row.cols[1]:SetTextColor(gr, gg, gb)
            row.cols[2]:SetText(r.name or "?"); row.cols[2]:SetTextColor(cr[1], cr[2], cr[3])
            row.cols[3]:SetText(string.format("%d/%d", r.unflasked or 0, r.pulls or 0))
            if (r.unflasked or 0) > 0 then row.cols[3]:SetTextColor(0.96, 0.40, 0.40) end
            row.cols[4]:SetText(tostring(r.pots or 0))
            if (r.pots or 0) == 0 then row.cols[4]:SetTextColor(0.96, 0.68, 0.30) end
            row.cols[5]:SetText(string.format("%d(%d)", r.deaths or 0, r.noDefDth or 0))
            local flagTxt = "Clean"
            if (r.badGear and r.badGear ~= "None") and (r.missEnch and r.missEnch ~= "None") then
                flagTxt = r.missEnch .. " | " .. r.badGear
                row.cols[6]:SetTextColor(0.96, 0.40, 0.40)
            elseif r.badGear and r.badGear ~= "None" then
                flagTxt = r.badGear
                row.cols[6]:SetTextColor(0.96, 0.40, 0.40)
            elseif r.missEnch and r.missEnch ~= "None" then
                flagTxt = "Ench: " .. r.missEnch
                row.cols[6]:SetTextColor(0.96, 0.72, 0.32)
            else
                row.cols[6]:SetTextColor(0.41, 0.85, 0.57)
            end
            row.cols[6]:SetText(string.sub(flagTxt, 1, 34))
            local fx = (r.flexSummary and r.flexSummary ~= "") and r.flexSummary or "-"
            row.cols[7]:SetText(string.sub(fx, 1, 34))
            if fx ~= "-" then row.cols[7]:SetTextColor(0.55, 0.78, 0.98) else row.cols[7]:SetTextColor(0.45, 0.48, 0.56) end
        end
        y = y - rowH
    end
    contentFrame:SetHeight(math.max(300, (#list + 1) * rowH + 10))
end

local function SetTab(tab)
    activeTab = tab
    tabSpendBtn.isActive = (tab == "spend")
    tabHygieneBtn.isActive = (tab == "hygiene")
    tabSpendBtn.bg:SetColorTexture(tab == "spend" and 0.20 or 0.18, tab == "spend" and 0.44 or 0.20, tab == "spend" and 0.62 or 0.26, 1)
    tabHygieneBtn.bg:SetColorTexture(tab == "hygiene" and 0.20 or 0.18, tab == "hygiene" and 0.44 or 0.20, tab == "hygiene" and 0.62 or 0.26, 1)
    RenderTable()
end

local function PostChatSummary(channel)
    local data = ForeverRaidAudit_LiveData
    if not data or not data.raiders or #data.raiders == 0 then
        print("|cfff0c34e[ForeverRaidAudit]|r No live raid data loaded.")
        return
    end
    local target = channel
    if target == "RAID" and not IsInRaid() then
        target = IsInGroup() and "PARTY" or "SAY"
    end
    if activeTab == "spend" then
        SendChatMessage(string.format("[RaidAudit] %s (%d pulls) | Guild Total: %.1fg (%d raiders)",
            data.zone or "Raid", data.pulls or 0, data.guildTotalG or 0, #data.raiders), target)
        local top = {}
        for i = 1, math.min(5, #data.raiders) do
            local r = data.raiders[i]
            table.insert(top, string.format("#%d %s %.1fg", i, r.name, r.totalG or 0))
        end
        SendChatMessage("[RaidAudit] Top Spend: " .. table.concat(top, " | "), target)
    else
        SendChatMessage(string.format("[RaidAudit] %s Hygiene (%d pulls) | Missing Core Ench: %d | Bad Gear Pulls: %d | No-Flask: %d",
            data.zone or "Raid", data.pulls or 0, data.missingCoreRaiders or 0, data.badGearPulls or 0, data.unflaskedPulls or 0), target)
    end
end

local function BuildUI()
    mainFrame = CreateFrame("Frame", "ForeverRaidAuditFrame", UIParent)
    mainFrame:SetSize(840, 540)
    mainFrame:SetPoint("CENTER")
    mainFrame:SetMovable(true)
    mainFrame:EnableMouse(true)
    mainFrame:RegisterForDrag("LeftButton")
    mainFrame:SetScript("OnDragStart", mainFrame.StartMoving)
    mainFrame:SetScript("OnDragStop", mainFrame.StopMovingOrSizing)
    mainFrame:SetFrameStrata("DIALOG")
    SetSolidBg(mainFrame, 0.08, 0.09, 0.12, 0.96)
    AddBorder(mainFrame, 0.28, 0.32, 0.42, 1)
    tinsert(UISpecialFrames, "ForeverRaidAuditFrame")

    -- Top gold accent bar
    local accent = mainFrame:CreateTexture(nil, "OVERLAY")
    accent:SetColorTexture(0.95, 0.78, 0.32, 1)
    accent:SetPoint("TOPLEFT", 0, 0); accent:SetPoint("TOPRIGHT", 0, 0); accent:SetHeight(3)

    local title = mainFrame:CreateFontString(nil, "OVERLAY", "GameFontNormalLarge")
    title:SetPoint("TOPLEFT", 14, -12)
    title:SetText("|cfff0c34eForever Raid Audit|r  |cff9aa3b8(Live)|r")

    headerMeta = mainFrame:CreateFontString(nil, "OVERLAY", "GameFontHighlightSmall")
    headerMeta:SetPoint("TOPLEFT", 14, -34)
    headerMeta:SetTextColor(0.68, 0.73, 0.82)

    local closeBtn = MakeButton(mainFrame, "X", 24, 24)
    closeBtn:SetPoint("TOPRIGHT", -10, -10)
    closeBtn:SetScript("OnClick", function()
        mainFrame:Hide()
        if ForeverRaidAuditDB then ForeverRaidAuditDB.wasOpen = false end
    end)

    tabSpendBtn = MakeButton(mainFrame, "Consume Spend", 120, 24)
    tabSpendBtn:SetPoint("TOPRIGHT", -166, -10)
    tabSpendBtn:SetScript("OnClick", function() SetTab("spend") end)

    tabHygieneBtn = MakeButton(mainFrame, "Raid Hygiene", 116, 24)
    tabHygieneBtn:SetPoint("TOPRIGHT", -44, -10)
    tabHygieneBtn:SetScript("OnClick", function() SetTab("hygiene") end)

    -- Summary strip
    local sumBox = CreateFrame("Frame", nil, mainFrame)
    sumBox:SetPoint("TOPLEFT", 12, -54)
    sumBox:SetPoint("TOPRIGHT", -12, -54)
    sumBox:SetHeight(42)
    SetSolidBg(sumBox, 0.12, 0.14, 0.19, 1)
    AddBorder(sumBox, 0.22, 0.25, 0.33, 1)

    summaryText = sumBox:CreateFontString(nil, "OVERLAY", "GameFontNormal")
    summaryText:SetPoint("TOPLEFT", 10, -6)
    summaryText:SetTextColor(0.95, 0.96, 0.98)

    roleText = sumBox:CreateFontString(nil, "OVERLAY", "GameFontHighlightSmall")
    roleText:SetPoint("BOTTOMLEFT", 10, 6)
    roleText:SetTextColor(0.66, 0.71, 0.80)

    -- Scroll table
    scrollFrame = CreateFrame("ScrollFrame", "ForeverRaidAuditScroll", mainFrame, "UIPanelScrollFrameTemplate")
    scrollFrame:SetPoint("TOPLEFT", 12, -104)
    scrollFrame:SetPoint("BOTTOMRIGHT", -32, 42)

    contentFrame = CreateFrame("Frame", nil, scrollFrame)
    contentFrame:SetSize(796, 400)
    scrollFrame:SetScrollChild(contentFrame)

    -- Bottom footer controls
    local reloadBtn = MakeButton(mainFrame, "/reload to Sync", 112, 24)
    reloadBtn:SetPoint("BOTTOMLEFT", 12, 10)
    reloadBtn:SetScript("OnClick", function()
        if ForeverRaidAuditDB then ForeverRaidAuditDB.wasOpen = true end
        ReloadUI()
    end)

    local postRaidBtn = MakeButton(mainFrame, "Post -> Raid", 96, 24)
    postRaidBtn:SetPoint("BOTTOMLEFT", 132, 10)
    postRaidBtn:SetScript("OnClick", function() PostChatSummary("RAID") end)

    local postOffBtn = MakeButton(mainFrame, "Post -> Officer", 106, 24)
    postOffBtn:SetPoint("BOTTOMLEFT", 236, 10)
    postOffBtn:SetScript("OnClick", function() PostChatSummary("OFFICER") end)

    local autoLogChk = CreateFrame("CheckButton", "ForeverRaidAuditAutoLogChk", mainFrame, "UICheckButtonTemplate")
    autoLogChk:SetSize(22, 22)
    autoLogChk:SetPoint("BOTTOMRIGHT", -165, 11)
    local autoLbl = mainFrame:CreateFontString(nil, "OVERLAY", "GameFontHighlightSmall")
    autoLbl:SetPoint("LEFT", autoLogChk, "RIGHT", 2, 0)
    autoLbl:SetText("Auto /combatlog in Raids")
    autoLogChk:SetScript("OnClick", function(self)
        ForeverRaidAuditDB.autoLog = self:GetChecked() and true or false
        if ForeverRaidAuditDB.autoLog then
            local _, itype = IsInInstance()
            if itype == "raid" and not LoggingCombat() then LoggingCombat(true) end
        end
    end)
    mainFrame.autoLogChk = autoLogChk

    mainFrame:SetScript("OnShow", function()
        if ForeverRaidAuditDB then ForeverRaidAuditDB.wasOpen = true end
        RenderTable()
    end)
    mainFrame:Hide()

    -- Tiny draggable toggle pill so you can open/close anytime without typing /fra
    miniBtn = MakeButton(UIParent, "|cfff0c34eFRA|r", 42, 22)
    miniBtn:SetPoint("TOPRIGHT", Minimap, "BOTTOMLEFT", 10, 10)
    miniBtn:SetMovable(true)
    miniBtn:EnableMouse(true)
    miniBtn:RegisterForDrag("LeftButton")
    miniBtn:SetScript("OnDragStart", miniBtn.StartMoving)
    miniBtn:SetScript("OnDragStop", miniBtn.StopMovingOrSizing)
    miniBtn:SetScript("OnClick", function()
        if mainFrame:IsShown() then
            mainFrame:Hide()
            if ForeverRaidAuditDB then ForeverRaidAuditDB.wasOpen = false end
        else
            mainFrame:Show()
        end
    end)
    miniBtn:SetScript("OnEnter", function(self)
        self.bg:SetColorTexture(0.25, 0.29, 0.38, 1)
        GameTooltip:SetOwner(self, "ANCHOR_LEFT")
        GameTooltip:AddLine("|cfff0c34eForever Raid Audit|r")
        local d = ForeverRaidAudit_LiveData
        if d and d.pulls then
            GameTooltip:AddLine(string.format("%s: %d pulls | %.1fg total", d.zone or "Raid", d.pulls, d.guildTotalG or 0), 0.9, 0.92, 0.96)
            GameTooltip:AddLine("Synced: " .. (d.updatedAt or "?"), 0.65, 0.70, 0.80)
        else
            GameTooltip:AddLine("Click to open (/fra). Drag to move.", 0.75, 0.78, 0.85)
        end
        GameTooltip:Show()
    end)
    miniBtn:SetScript("OnLeave", function(self)
        self.bg:SetColorTexture(0.18, 0.20, 0.26, 1)
        GameTooltip:Hide()
    end)
end

local evt = CreateFrame("Frame")
evt:RegisterEvent("PLAYER_LOGIN")
evt:RegisterEvent("PLAYER_ENTERING_WORLD")
evt:RegisterEvent("ZONE_CHANGED_NEW_AREA")
evt:SetScript("OnEvent", function(self, event)
    if event == "PLAYER_LOGIN" then
        ForeverRaidAuditDB = ForeverRaidAuditDB or { wasOpen = false, autoLog = true }
        BuildUI()
        mainFrame.autoLogChk:SetChecked(ForeverRaidAuditDB.autoLog and true or false)
        SetTab("spend")
        if ForeverRaidAuditDB.wasOpen then mainFrame:Show() end
        if ForeverRaidAudit_LiveData and ForeverRaidAudit_LiveData.pulls then
            print(string.format("|cfff0c34e[ForeverRaidAudit]|r Loaded live data: %s (%d pulls, %.1fg total, synced %s). Type |cff69ccf0/fra|r to view.",
                ForeverRaidAudit_LiveData.zone or "Raid", ForeverRaidAudit_LiveData.pulls or 0,
                ForeverRaidAudit_LiveData.guildTotalG or 0, ForeverRaidAudit_LiveData.updatedAt or "?"))
        end
    end
    if ForeverRaidAuditDB and ForeverRaidAuditDB.autoLog then
        local _, itype = IsInInstance()
        if itype == "raid" and not LoggingCombat() then
            LoggingCombat(true)
            print("|cfff0c34e[ForeverRaidAudit]|r Auto-enabled Advanced Combat Logging for raid.")
        end
    end
end)

SLASH_FOREVERRAIDAUDIT1 = "/fra"
SLASH_FOREVERRAIDAUDIT2 = "/raidaudit"
SlashCmdList["FOREVERRAIDAUDIT"] = function()
    if not mainFrame then return end
    if mainFrame:IsShown() then
        mainFrame:Hide()
        if ForeverRaidAuditDB then ForeverRaidAuditDB.wasOpen = false end
    else
        mainFrame:Show()
    end
end
