import {expect, test} from "@playwright/test";

test("archive opens first without loading documents and short names are loaded independently", async ({page}) => {
  await page.addInitScript(() => {
    const calls: string[] = [];
    const listeners: ((event: {data:unknown}) => void)[] = [];
    let releaseNames: (()=>void) | undefined;
    let releaseArchive: (()=>void) | undefined;
    let holdArchive=false;
    const host={
      calls,
      holdArchive:()=>{holdArchive=true;},
      releaseNames:()=>releaseNames?.(),
      releaseArchive:()=>releaseArchive?.()
    };
    Object.assign(window,{klPerfHost:host});
    const card={
      id:"00000000000000000000000000000001",number:"K/42/2026",
      date:"2026-12-17",client:"Pełna nazwa gospodarstwa",document:"FS 42/2026",
      lookupScope:"SQL|SUBIEKT",lookupPayerId:10
    };
    const respond=(id:string,data:unknown)=>queueMicrotask(()=>{
      listeners.forEach(listener=>listener({data:{id,ok:true,data}}));
    });
    const bridge={
      addEventListener(_type:string,listener:(event:{data:unknown})=>void){listeners.push(listener);},
      postMessage(message:Record<string,unknown>){
        const action=String(message.action);
        const id=String(message._bridgeRequestId??message.id);
        calls.push(action);
        if(action==="cancelRequest")return;
        if(action==="savedCards"){
          if(holdArchive)releaseArchive=()=>respond(id,[card]);
          else respond(id,[card]);
        }else if(action==="savedCardShortNames"){
          releaseNames=()=>respond(id,{[card.id]:"Gospodarstwo"});
        }else if(action==="searchDocuments"){
          respond(id,{items:[],truncated:false,cached:false,loadedAt:new Date().toISOString()});
        }else if(action==="getProgramVersion")respond(id,{version:"test"});
        else respond(id,[]);
      }
    };
    Object.defineProperty(window,"chrome",{value:{...(window.chrome??{}),webview:bridge},configurable:true});
  });
  const calls=()=>page.evaluate(()=>
    (window as unknown as {klPerfHost:{calls:string[]}}).klPerfHost.calls);
  await page.goto("/");
  await expect(page.getByText("K/42/2026",{exact:true})).toBeVisible();
  expect(await calls()).not.toContain("searchDocuments");
  await expect.poll(calls).toContain("savedCardShortNames");
  await page.evaluate(()=>(window as unknown as {klPerfHost:{releaseNames:()=>void}}).klPerfHost.releaseNames());
  await expect(page.getByText("Gospodarstwo",{exact:true})).toBeVisible();

  const initialReads=(await calls()).filter(action=>action==="savedCards").length;
  await page.getByPlaceholder("Numer K/…/rok, klient lub dokument").fill("K/42/2026");
  await expect.poll(async()=> (await calls()).filter(action=>action==="savedCards").length).toBeGreaterThan(initialReads);
  await expect(page.getByText("K/42/2026",{exact:true})).toBeVisible();
  await page.getByRole("navigation",{name:"Nawigacja Karty Leczenia"}).getByRole("button",{name:"Dokumenty",exact:true}).click();
  await expect.poll(calls).toContain("searchDocuments");
  await page.evaluate(()=>(window as unknown as {klPerfHost:{holdArchive:()=>void}}).klPerfHost.holdArchive());
  await page.getByRole("navigation",{name:"Nawigacja Karty Leczenia"}).getByRole("button",{name:"Karty leczenia",exact:true}).click();
  await expect(page.getByPlaceholder("Numer K/…/rok, klient lub dokument")).toHaveValue("K/42/2026");
  // The host is withholding the next archive response. The list still works.
  await expect(page.getByText("K/42/2026",{exact:true})).toBeVisible();
});
