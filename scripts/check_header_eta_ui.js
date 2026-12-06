"use strict";
const fs=require("fs"),vm=require("vm"),assert=require("assert/strict");
const root=process.argv[2],expected=process.argv[3]||"hidden",html=fs.readFileSync(root+"/src/Node.Host/wwwroot/index.html","utf8");
const header=html.match(/<header>([\s\S]*?)<\/header>/)?.[1]||"",tag=header.match(/<span\b[^>]*\bid="taskRemaining"[^>]*>/)?.[0]||"",has=!!tag,hidden=/\bhidden(?:\s|>|=)/.test(tag),elapsed=/id="taskElapsed"/.test(header),refresh=/id="taskRefreshAge"/.test(header);
if(expected==="hidden"){assert(has&&hidden&&elapsed&&refresh);assert(html.includes("'条/小时 · 预计剩余 '"));assert(!/taskRemaining[^;\n]*\.hidden\s*=\s*false/.test(html));}
if(expected==="visible")assert(has&&!hidden&&elapsed&&refresh);
if(expected==="original")assert(!has);
console.log(JSON.stringify({expected,topRemainingElementPresent:has,topRemainingVisible:has&&!hidden,elapsedRetained:elapsed,refreshAgeRetained:refresh,progressAreaEtaRetained:html.includes("'条/小时 · 预计剩余 '"),newVisibilityChecks:4,externalRequests:0}));
