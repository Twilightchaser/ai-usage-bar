// ==UserScript==
// @name         AI Usage Desktop Bridge (Gemini + ChatGPT)
// @name:zh-CN   AI 额度桌面悬浮条同步脚本（Gemini + ChatGPT）
// @namespace    ai-usage-desktop-bridge
// @version      2.1.0
// @description  Silently syncs Gemini and ChatGPT usage quotas to the local Windows AIUsageBar floating widget.
// @match        https://gemini.google.com/*
// @match        https://chatgpt.com/*
// @grant        GM_xmlhttpRequest
// @grant        GM_getValue
// @grant        GM_setValue
// @grant        GM_registerMenuCommand
// @connect      localhost
// @run-at       document-idle
// @noframes
// @license      GPL-3.0-or-later
// ==/UserScript==

(() => {
  'use strict';

  const BRIDGE_PORT = 27182;
  const BRIDGE_URL = `http://localhost:${BRIDGE_PORT}/update`;
  const POLL_MS = 60_000;
  const HOST = location.hostname;

  function postToDesktop(payload) {
    return new Promise((resolve) => {
      try {
        GM_xmlhttpRequest({
          method: 'POST',
          url: BRIDGE_URL,
          headers: { 'Content-Type': 'application/json', 'X-AI-Usage-Bridge': 'v2' },
          data: JSON.stringify(payload),
          timeout: 4000,
          onload: (response) => resolve(response.status >= 200 && response.status < 300),
          onerror: () => resolve(false),
          ontimeout: () => resolve(false),
        });
      } catch {
        resolve(false);
      }
    });
  }

  // =========================================================================
  // 1. GEMINI SYNC (adapted from Noctyn / omp, Gemini Inline Usage Tracker, GPL-3.0; https://github.com/Noctyn/gemini-inline-usage-tracker)
  // =========================================================================
  if (HOST.includes('gemini.google.com')) {
    const SESSION_WINDOW_MS = 5 * 3600 * 1000;
    const WEEKLY_WINDOW_MS = 7 * 24 * 3600 * 1000;

    function repairAndParseJson(text) {
      let cur = text;
      for (let attempt = 0; attempt < 8; attempt++) {
        try {
          return JSON.parse(cur);
        } catch (err) {
          const m = String(err?.message || '').match(/Expected ',' or '\]' after array element in JSON at position (\d+)/);
          if (!m) return null;
          const pos = Number(m[1]);
          if (!Number.isFinite(pos) || pos <= 0 || pos >= cur.length) return null;
          cur = `${cur.slice(0, pos)},${cur.slice(pos)}`;
        }
      }
      return null;
    }

    function extractBalancedObjects(text) {
      const out = [];
      let inStr = false, escaped = false, depth = 0, start = -1;
      for (let i = 0; i < text.length; i++) {
        const ch = text[i];
        if (inStr) {
          if (escaped) escaped = false;
          else if (ch === '\\') escaped = true;
          else if (ch === '"') inStr = false;
          continue;
        }
        if (ch === '"') { inStr = true; continue; }
        if (ch === '{') {
          if (depth === 0) start = i;
          depth++;
        } else if (ch === '}') {
          if (depth > 0) {
            depth--;
            if (depth === 0 && start !== -1) {
              const parsed = repairAndParseJson(text.slice(start, i + 1));
              if (parsed && typeof parsed === 'object') out.push(parsed);
              start = -1;
            }
          }
        }
      }
      return out;
    }

    function parseUsageChunks(html) {
      const streams = new Map();
      for (const m of html.matchAll(/<script(?:\s+[^>]*)?>([\s\S]*?)<\/script>/gi)) {
        const content = (m[1] || '').trim();
        if (!content.startsWith('{') || !content.includes('"chunk"')) continue;
        try {
          const parsed = JSON.parse(content);
          for (const ev of parsed.events || []) {
            if (ev.kind === 'chunk' && typeof ev.chunk === 'string') {
              const sid = ev.id || '__default__';
              if (!streams.has(sid)) streams.set(sid, []);
              streams.get(sid).push(ev.chunk);
            }
          }
        } catch {}
      }
      const items = [];
      for (const chunks of streams.values()) {
        const joined = chunks.join('');
        const direct = repairAndParseJson(joined);
        if (direct != null) {
          if (Array.isArray(direct)) items.push(...direct);
          else items.push(direct);
        } else {
          items.push(...extractBalancedObjects(joined));
        }
      }
      return items;
    }

    function parseTier(rawTier) {
      const raw = String(rawTier || '').trim().toUpperCase();
      if (!raw) return '';
      if (/ULTRA_?LITE|TIER_?NEON|(?:^|_)NEON(?:_|$)/.test(raw)) return 'ULTRA_LITE';
      if (/TIER_?2|ULTRA/.test(raw)) return 'ULTRA';
      if (/TIER_?1|PRO/.test(raw)) return 'PRO';
      if (/(?:^|_)LITE(?:_|$)|PLUS/.test(raw)) return 'PLUS';
      if (/FREE|BASIC(?:_?USER)?|TIER_?0/.test(raw)) return 'FREE';
      return raw;
    }

    function findUsageInfo(root) {
      const visited = new Set();
      const search = (node, mode) => {
        if (!node || typeof node !== 'object' || visited.has(node)) return null;
        visited.add(node);
        if (Array.isArray(node.pools)) {
          const ok = mode === 'metrics'
            ? node.pools.some((p) => p && typeof p.percentageUsed === 'number')
            : node.pools.length > 0;
          if (ok) return node;
        }
        for (const val of Object.values(node)) {
          const found = search(val, mode);
          if (found) return found;
        }
        return null;
      };
      for (const mode of ['metrics', 'nonempty']) {
        visited.clear();
        const found = search(root, mode);
        if (found) return found;
      }
      return null;
    }

    function parseResetMs(pool) {
      const candidates = [
        pool?.gxu?.windowRefreshesAt, pool?.resetTime,
        pool?.resetAt,
        pool?.nextResetTime,
        pool?.windowEndTime,
      ];
      for (const c of candidates) {
        if (typeof c === 'number' && c > 1e9) return c < 1e12 ? c * 1000 : c;
        if (typeof c === 'string' && c) {
          const t = Date.parse(c);
          if (Number.isFinite(t)) return t;
        }
      }
      if (typeof pool?.secondsUntilReset === 'number') {
        return Date.now() + pool.secondsUntilReset * 1000;
      }
      return 0;
    }

    function getGeminiUserInfo() {
      let match = location.pathname.match(/^\/u\/(\d+)/);
      if (!match) {
        const authuser = new URLSearchParams(location.search).get('authuser');
        if (authuser && /^\d+$/.test(authuser)) match = [null, authuser];
      }
      const usagePath = match ? `/u/${match[1]}/usage` : '/usage';
      const aria = document.querySelector('a[aria-label*="Google"][aria-label*="@"]')?.getAttribute('aria-label') || '';
      const emailMatch = aria.match(/\(([^)]+@[^)]+)\)/);
      const email = emailMatch ? emailMatch[1].trim() : '';
      return { usagePath, email };
    }

    async function syncGemini() {
      try {
        const { usagePath } = getGeminiUserInfo();
        const res = await fetch(usagePath, { credentials: 'include', cache: 'no-store' });
        if (!res.ok) return;
        const html = await res.text();
        const items = parseUsageChunks(html);
        const info = findUsageInfo(items);
        if (!info) return;

        const pools = Array.isArray(info.pools) ? info.pools : [];
        let sessionPool = null;
        let weeklyPool = null;

        for (const p of pools) {
          const typeStr = String(p?.poolType || p?.type || p?.name || p?.windowType || '').toUpperCase();
          const resetAt = parseResetMs(p);
          const rem = resetAt > Date.now() ? resetAt - Date.now() : 0;
          if (/WEEK|7D|SEVEN_DAY/.test(typeStr) || rem > 12 * 3600 * 1000) {
            if (!weeklyPool) weeklyPool = p;
          } else {
            if (!sessionPool) sessionPool = p;
          }
        }
        sessionPool = pools.find(p => p?.poolType === 'GXU_FIVE_HOURLY' && typeof p.percentageUsed === 'number') || null;
        weeklyPool = pools.find(p => p?.poolType === 'GXU_WEEKLY' && typeof p.percentageUsed === 'number') || null;

        const payload = {
          provider: 'gemini',
          tier: parseTier(info.subscriptionTier),
          mode: 'official',
          account: "",
          updatedAt: Date.now(),
          session: sessionPool ? {
            label: '5小时窗口',
            pct: Math.max(0, Math.min(100, Number(sessionPool.percentageUsed) * 100)),
            hasPct: true,
            resetAt: parseResetMs(sessionPool),
            windowMs: SESSION_WINDOW_MS,
          } : null,
          weekly: weeklyPool ? {
            label: '7天周限额',
            pct: Math.max(0, Math.min(100, Number(weeklyPool.percentageUsed) * 100)),
            hasPct: true,
            resetAt: parseResetMs(weeklyPool),
            windowMs: WEEKLY_WINDOW_MS,
          } : null,
        };
        await postToDesktop(payload);
      } catch (err) {
        console.debug('[AIUsageBridge][Gemini]', err);
      }
    }

    GM_registerMenuCommand('🔄 立即同步 Gemini 额度到悬浮条', syncGemini);
    setTimeout(syncGemini, 2500);
    setInterval(() => {
      if (document.visibilityState === 'visible') syncGemini();
    }, POLL_MS);
    document.addEventListener('visibilitychange', () => {
      if (document.visibilityState === 'visible') syncGemini();
    });
  }

  // =========================================================================
  // 2. CHATGPT: Work/Codex shared quota; do not estimate ordinary messages.
  if (HOST === 'chatgpt.com') {
    const CACHE = 'codex_shared_cache_v2'; const loadedAt=Date.now(); let lastDomSignature='',domUpdatedAt=loadedAt;
    function metric(w, label, seconds) {
      if (!w || typeof w !== 'object') return null;
      const used = typeof w.used_percent === 'number' ? w.used_percent : w.percent_used;
      if (typeof used !== 'number' || !Number.isFinite(used)) return null;
      let resetAt = 0;
      if (typeof w.reset_at === 'number') resetAt = w.reset_at < 1e12 ? w.reset_at * 1000 : w.reset_at;
      else if (typeof w.reset_after_seconds === 'number') resetAt = Date.now() + w.reset_after_seconds * 1000;
      return {label, pct:Math.max(0,Math.min(100,used)),hasPct:true,resetAt,windowMs:Number(w.limit_window_seconds||seconds)*1000};
    }
    function usagePage() { return location.pathname.startsWith('/settings/usage') && (!new URLSearchParams(location.search).get('tab') || new URLSearchParams(location.search).get('tab')==='overview'); }
    function parseResetText(text, ts) {
      const date = String(text).match(/(\d{4})年(\d{1,2})月(\d{1,2})日[^\d]*GMT([+-]\d{1,2})(?::(\d{2}))?\s+(\d{1,2}):(\d{2}):(\d{2})/);
      if(date){const z=Number(date[4])*60+(date[4].startsWith('-')?-1:1)*Number(date[5]||0);return Date.UTC(+date[1],+date[2]-1,+date[3],+date[6],+date[7],+date[8])-z*60000;}
      const en=Date.parse(text); if(Number.isFinite(en)&&/\d{4}/.test(text))return en;
      if(!/后重置|resets? in/i.test(text))return 0;
      const d=Number(text.match(/(\d+)\s*(?:天|days?)/i)?.[1]||0);
      const h=Number(text.match(/(\d+)\s*(?:小时|hours?)/i)?.[1]||0);
      const m=Number(text.match(/(\d+)\s*(?:分钟|minutes?)/i)?.[1]||0);
      return (d+h+m)>0?ts+(d*86400+h*3600+m*60)*1000:0;
    }
    function readUsagePage() {
      if(!usagePage())return null;
      const windows=[];
      for(const bar of document.querySelectorAll('[role="progressbar"],progress')){
        let label=bar.getAttribute('aria-label')||'';
        for (const id of (bar.getAttribute('aria-labelledby')||'').split(/\s+/))label+=' '+(document.getElementById(id)?.textContent||'');
        let host=bar.parentElement;
        for(let i=0;i<6&&host;i++,host=host.parentElement){
          const txt=host.innerText||'';
          const combined=label+' '+txt;
          const isShort=/5\s*小时限额|5\s*hour/i.test(combined);
          const isWeek=/每周限额|weekly limit/i.test(combined);
          if(isShort===isWeek)continue;
          const remAttr=bar.getAttribute('aria-valuenow')??bar.getAttribute('value');
          const rem=remAttr!==null?Number(remAttr):Number(txt.match(/剩余\s*(\d+(?:\.\d+)?)%|(\d+(?:\.\d+)?)%\s*remaining/i)?.slice(1).find(Boolean));
          if(!Number.isFinite(rem)||rem<0||rem>100)continue;
          let reset=0;
          for(const el of host.querySelectorAll('[title],[aria-label],[data-state]')){
            reset=parseResetText(el.getAttribute('title')||el.getAttribute('aria-label')||'',Date.now());if(reset)break;
          }
          if(!reset)reset=parseResetText(txt,Date.now());
          if(!reset && !/后重置|resets? in/i.test(txt))continue;
          windows.push({kind:isShort?'session':'weekly',label:isShort?'5小时窗口':'7天周限额',pct:100-rem,hasPct:true,resetAt:reset,windowMs:(isShort?18000:604800)*1000}); break;
        }
      }
      const session=windows.find(w=>w.kind==='session')||null, weekly=windows.find(w=>w.kind==='weekly')||null;
      if(!session&&!weekly)return null;
      const signature=JSON.stringify([session?.pct,weekly?.pct]);
      if(lastDomSignature&&lastDomSignature!==signature)domUpdatedAt=Date.now();
      lastDomSignature=signature;
      const tier=document.querySelector('main')?.innerText?.match(/ChatGPT\s+(Plus|Pro|Go|Free|Ultra|Team)/i)?.[1]||'';
      return {provider:'chatgpt',tier:tier.toUpperCase(),mode:'codex',updatedAt:domUpdatedAt,session,weekly};
    }
    async function getUsage() {
      const dom=readUsagePage();if(dom)return dom;
      for (const path of ['/backend-api/wham/usage','/backend-api/codex/usage']) {
        try {
          const res=await fetch(path,{credentials:'include',cache:'no-store'});
          if(!res.ok) continue;
          const j=await res.json();
          const limits=j.rate_limit||j.usage||j;
          const session=metric(limits.primary_window,'5小时窗口',18000);
          const weekly=metric(limits.secondary_window,'7天周限额',604800);
          if(session||weekly) return {provider:'chatgpt',tier:String(j.plan_type||j.plan||'').toUpperCase(),mode:'codex',updatedAt:Date.now(),session,weekly};
        }catch{}
      }
      return null;
    }
    let syncing=false;
    async function syncChatGPT() {
      if(syncing)return; syncing=true;
      try {
        const fresh=await getUsage();
        if(fresh)GM_setValue(CACHE,fresh);
        const cached=GM_getValue(CACHE,null);
        if(fresh||cached)await postToDesktop(fresh||cached);
        else if(usagePage() && Date.now()-loadedAt>30000) await postToDesktop({provider:'chatgpt',mode:'unavailable',updatedAt:Date.now(),statusText:'待官方页面同步',session:null,weekly:null});
      }finally{syncing=false;}
    }
    GM_registerMenuCommand('立即同步 Work/Codex 额度',syncChatGPT);
    setTimeout(syncChatGPT,2500);
    setInterval(()=>{if(usagePage()||document.visibilityState==='visible')syncChatGPT();},POLL_MS); setInterval(()=>{if(usagePage()&&document.visibilityState==='hidden')location.reload();},300000);
    document.addEventListener('visibilitychange',()=>{if(document.visibilityState==='visible')syncChatGPT();});
  }
})();