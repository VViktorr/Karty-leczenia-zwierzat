import {lazy, Suspense, useEffect, useState} from "react";
import {Alert, Button, Checkbox, Input, Segmented, Modal, Select, Space, Spin, Table, Typography} from "antd";
import {invoke} from "./bridge";

const Viewer=lazy(()=>import("./ChplPdfViewer"));
type Payer={id:number;name:string;symbol:string;address:string;town:string;phone:string;email:string;receivable:number;payable:number};
type Row={id:number;number:string;payer:string;address:string;due:string|null;original:number;remaining:number;late:boolean;created:string|null;daysLate:number};
type Report={rows:Row[];total:number;debt:number;overdue:number;recipient:string|null;revision:string;signerOptions:string[];documentSigners:string[]};
type Output={base64?:string;name?:string;cancelled?:boolean};
const currency=new Intl.NumberFormat("pl-PL",{style:"currency",currency:"PLN"});
const money=(value:number)=>currency.format(value);

export default function Statements(){
  const [query,setQuery]=useState("");
  const [payers,setPayers]=useState<Payer[]>([]);
  const [onlyOpen,setOnlyOpen]=useState(true);
  const [kind,setKind]=useState(39);
  const [status,setStatus]=useState("open");
  const [start,setStart]=useState("");
  const [finish,setFinish]=useState("");
  const [loading,setLoading]=useState(false);
  const [listError,setListError]=useState("");
  const [payer,setPayer]=useState<number>();
  const [mode,setMode]=useState("all");
  const [revision,setRevision]=useState(0);
  const [report,setReport]=useState<Report>();
  const [signature,setSignature]=useState<{payer:number;name:string}>();
  const signer=signature && signature.payer===payer ? signature.name : null;
  const [busy,setBusy]=useState(false);
  const [output,setOutput]=useState(false);
  const [error,setError]=useState("");
  const [preview,setPreview]=useState<{url:string;name:string}>();
  useEffect(()=>()=>{if(preview)URL.revokeObjectURL(preview.url)},[preview]);

  const sales=kind===39;
  const selected=payers.find(p=>p.id===payer);
  const signerValid=signer===null || signer==="" || !!report?.signerOptions.includes(signer);
  const balance=(p:Payer)=>sales?p.receivable:p.payable;
  const clear=()=>{setReport(undefined);setError("");setPayer(undefined);setPayers([])};
  const changeFilter=()=>{setLoading(true);setReport(undefined);setError("")};
  const refresh=()=>{setReport(undefined);setRevision(v=>v+1)};
  useEffect(()=>{
    const key=(e:KeyboardEvent)=>{if(e.key==="F5"&&!preview){e.preventDefault();if(!output)refresh()}};
    window.addEventListener("keydown",key);
    return ()=>window.removeEventListener("keydown",key);
  },[output,preview]);
  useEffect(()=>{
    const controller=new AbortController();
    const signal=controller.signal;
    setLoading(true);setListError("");
    const timer=setTimeout(async()=>{
      try{
        const data=await invoke<{items:Payer[]}>("statementPayers",{query,onlyOpen,kind,mode,status,start,finish},undefined,signal);
        if(!signal.aborted){
          setPayers(data.items);
          setPayer(old=>data.items.some(p=>p.id===old)?old:undefined);
        }
      }catch(e){if(!signal.aborted){setListError(String(e));setPayers([]);setPayer(undefined)}}
      finally{if(!signal.aborted)setLoading(false)}
    },200);
    return ()=>{clearTimeout(timer);controller.abort()};
  },[query,onlyOpen,kind,mode,status,start,finish,revision]);
  useEffect(()=>{
    setReport(undefined);setError("");
    if(!payer||loading){setBusy(false);return}
    const controller=new AbortController();
    const signal=controller.signal;
    setBusy(true);
    invoke<Report>("statementRows",{payerId:payer,kind,mode,status,start,finish},undefined,signal)
      .then(data=>{if(!signal.aborted)setReport(data)})
      .catch(e=>{if(!signal.aborted)setError(String(e))})
      .finally(()=>{if(!signal.aborted)setBusy(false)});
    return ()=>controller.abort();
  },[payer,kind,mode,status,start,finish,revision,loading]);

  async function pdf(target:"preview"|"save"|"email"){
    if(!signerValid||!sales||!report?.total||busy||loading||output)return;
    setOutput(true);setError("");
    try{
      const data=await invoke<Output>("statementPdf",{payerId:payer,kind,mode,status,start,finish,target,signer,revision:report.revision});
      if(data.base64){
        const bytes=Uint8Array.from(atob(data.base64),c=>c.charCodeAt(0));
        setPreview({url:URL.createObjectURL(new Blob([bytes],{type:"application/pdf"})),name:data.name||"Rozrachunki.pdf"});
      }
    }catch(e){setError(String(e))}
    finally{setOutput(false)}
  }
  const disabled=!signerValid||!report?.total||busy||loading||output;
  const total=payers.reduce((sum,p)=>sum+Math.round(balance(p)*100),0)/100;
  const choose=(id:number)=>{if(!output&&payer!==id){setReport(undefined);setPayer(id)}};
  return <section style={{overflow:"auto",padding:12,flex:1,minHeight:0,minWidth:0}}>
    <Space orientation="vertical" size={8} style={{width:"100%"}}>
      <Space wrap>
        <Segmented<number> disabled={output} value={kind} options={[{value:39,label:"Należności"},{value:40,label:"Zobowiązania"}]}
          onChange={v=>{clear();setKind(v)}}/>
        <Input allowClear maxLength={100} style={{width:285}} placeholder="Nazwa, symbol, adres lub dokument" value={query} disabled={output}
          onChange={e=>{clear();setQuery(e.target.value)}}/>
        <Checkbox checked={!onlyOpen} disabled={output} onChange={e=>{clear();setOnlyOpen(!e.target.checked)}}>Cała kartoteka</Checkbox>
        <Button disabled={output} loading={loading} onClick={refresh}>Odśwież (F5)</Button>
      </Space>
      <Space wrap>
        <label>Status rozliczenia <Select style={{width:180}} value={status} disabled={output}
          onChange={v=>{changeFilter();setStatus(v)}} options={[{value:"open",label:"Nierozliczone"},{value:"partial",label:"Częściowo rozliczone"},
          {value:"paid",label:"Rozliczone"},{value:"all",label:"Wszystkie"}]}/></label>
        <label>Termin płatności <Select style={{width:155}} value={mode} disabled={output}
          onChange={v=>{changeFilter();setMode(v)}} options={[{value:"all",label:"Wszystkie"},{value:"late",label:"Po terminie"},
          {value:"today",label:"Dzisiaj"},{value:"future",label:"Przed terminem"},{value:"none",label:"Bez terminu"}]}/></label>
        <label>Data powstania od <Input type="date" style={{width:148}} disabled={output} value={start} onChange={e=>{changeFilter();setStart(e.target.value)}}/></label>
        <label>do <Input type="date" style={{width:148}} disabled={output} value={finish} onChange={e=>{changeFilter();setFinish(e.target.value)}}/></label>
        <Button disabled={output} onClick={()=>{clear();setQuery("");setStart("");setFinish("");setStatus("open");setMode("all");setOnlyOpen(true);refresh()}}>Resetuj filtry</Button>
      </Space>
      {listError&&<Alert type="error" showIcon title={listError}/>}
      <Table<Payer> rowKey="id" virtual scroll={{x:1140,y:220}} loading={loading} size="small"
        pagination={false} dataSource={payers} locale={{emptyText:"Brak kontrahentów dla wybranych filtrów"}}
        onRow={p=>({onClick:()=>choose(p.id),style:{cursor:"pointer",background:p.id===payer?"rgba(45,146,224,.22)":undefined}})}
        columns={[
          {title:"Nazwa",width:255,ellipsis:true,sorter:(a,b)=>a.name.localeCompare(b.name,"pl"),
            render:(_,p)=><button type="button" disabled={output} style={{background:"none",border:0,color:"inherit",cursor:"pointer",font:"inherit",padding:0}} title={p.symbol} onClick={()=>choose(p.id)}>{p.name}</button>},
          {title:"Adres",dataIndex:"address",width:215,ellipsis:true},
          {title:"Telefon",dataIndex:"phone",width:130,ellipsis:true},
          {title:sales?"Należności w PLN":"Zobowiązania w PLN",align:"right",width:180,sorter:(a,b)=>balance(a)-balance(b),
            render:(_,p)=><Typography.Text strong type={sales&&balance(p)>0?"danger":undefined}>{money(balance(p))}</Typography.Text>},
          {title:"Miejscowość",dataIndex:"town",width:155,ellipsis:true},
          {title:"E-mail",dataIndex:"email",width:205,ellipsis:true}
        ]}/>
      <div style={{display:"flex",justifyContent:"space-between",borderBottom:"1px solid #8886",paddingBottom:8}}>
        <span>Kontrahenci ({payers.length})</span><strong>Razem {money(total)}</strong>
      </div>
      {(error||!selected)&&!listError&&<Typography.Text type={error?"danger":"secondary"}>{error||"Kliknij kontrahenta, aby zobaczyć jego rozrachunki."}</Typography.Text>}
      {selected&&<Space wrap>
        <Typography.Text strong>{selected.name} · {selected.symbol}</Typography.Text>
        {report&&<strong>Pozostało {money(sales?report.total:report.debt)}</strong>}
        {report&&sales&&<Typography.Text>Po terminie {money(report.overdue)}</Typography.Text>}
        {sales&&<>
          {report && <label>Wystawił(a) <Select<string> aria-label="Wystawił(a)" style={{width:310}}
            disabled={output||busy||loading} showSearch optionFilterProp="label"
            value={signer===null?"auto":signer===""?"blank":"person:"+signer}
            onChange={value=>setSignature(value==="auto"?undefined:{payer:selected.id,name:value==="blank"?"":value.slice(7)})}
            options={[
              {value:"auto",label:report.documentSigners.length===1?"Automatycznie · "+report.documentSigners[0]:"Automatycznie z dokumentów ("+report.documentSigners.length+")"},
              {value:"blank",label:"Puste miejsce na podpis"},
              ...report.signerOptions.map(name=>({value:"person:"+name,label:name}))
            ]}/></label>}
          {report&&!signerValid&&<Typography.Text type="danger">Wybierz wystawcę ponownie.</Typography.Text>}
          <Button disabled={disabled} onClick={()=>pdf("preview")}>Podgląd PDF</Button>
          <Button disabled={disabled} onClick={()=>pdf("save")}>Zapisz PDF</Button>
          <Button type="primary" disabled={disabled} onClick={()=>pdf("email")}>Przygotuj e-mail z PDF</Button>
          {output&&<Spin/>}
        </>}
      </Space>}
      {selected&&<Table<Row> rowKey="id" size="small" loading={busy} dataSource={report?.rows||[]} scroll={{x:930,y:290}}
        pagination={false} locale={{emptyText:"Brak rozrachunków w wybranym zakresie"}}
        columns={[
          {title:"Data powstania",dataIndex:"created",width:145},
          {title:"Dokument",dataIndex:"number",sorter:(a,b)=>a.number.localeCompare(b.number,"pl")},
          {title:"Termin płatności",width:150,render:(_,r)=><Typography.Text type={r.late&&r.remaining>0?"danger":undefined}>{r.due||"—"}</Typography.Text>},
          {title:"Dni spóźnienia",align:"right",width:130,render:(_,r)=>r.due&&r.remaining>0?r.daysLate:"—"},
          {title:"Pierwotnie",align:"right",width:135,dataIndex:"original",render:money},
          {title:sales?"Należność":"Zobowiązanie",align:"right",width:145,dataIndex:"remaining",render:money}
        ]}/>}
      {selected&&sales&&report&&<Typography.Text type="secondary">PDF obejmuje tylko otwarte należności w wybranym zakresie. Adres e-mail — {report.recipient||"uzupełnij w programie pocztowym"}</Typography.Text>}
    </Space>
    <Modal open={!!preview} width="88vw" footer={null} title="Informacja o stanie rozrachunków" onCancel={()=>setPreview(undefined)}>
      {preview&&<div style={{height:"75vh"}}><Suspense fallback={<Spin/>}><Viewer url={preview.url} name={preview.name}/></Suspense></div>}
    </Modal>
  </section>;
}
