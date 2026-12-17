import {lazy, Suspense, useEffect, useState} from "react";
import {Alert, Button, Checkbox, Input, Modal, Select, Space, Spin, Table, Typography} from "antd";
import {invoke} from "./bridge";

const Viewer=lazy(()=>import("./ChplPdfViewer"));
type Payer={id:number;name:string;symbol:string};
type Row={id:number;number:string;payer:string;address:string;due:string|null;original:number;remaining:number;late:boolean;created:string|null;daysLate:number};
type Report={rows:Row[];total:number;overdue:number;recipient:string|null;revision:string};
type Output={base64?:string;name?:string;cancelled?:boolean};
const currency=new Intl.NumberFormat("pl-PL",{style:"currency",currency:"PLN"});
const money=(value:number)=>currency.format(value);

export default function Statements(){
  const [query,setQuery]=useState("");
  const [payers,setPayers]=useState<Payer[]>([]);
  const [onlyOpen,setOnlyOpen]=useState(false);
  const [payer,setPayer]=useState<number>();
  const [mode,setMode]=useState("all");
  const [revision,setRevision]=useState(0);
  const [report,setReport]=useState<Report>();
  const [busy,setBusy]=useState(false);
  const [output,setOutput]=useState(false);
  const [error,setError]=useState("");
  const [preview,setPreview]=useState<{url:string;name:string}>();
  useEffect(()=>()=>{if(preview)URL.revokeObjectURL(preview.url)},[preview]);

  useEffect(()=>{
    const controller=new AbortController();
    const signal=controller.signal;
    setBusy(true);setError("");setReport(undefined);
    const timer=setTimeout(async()=>{
      try{
        if(payer){
          const data=await invoke<Report>("statementRows",{payerId:payer,mode},undefined,signal);
          if(!signal.aborted)setReport(data);
        }else{
          const data=await invoke<{items:Payer[]}>("statementPayers",{query,onlyOpen},undefined,signal);
          if(!signal.aborted){setPayers(data.items)}
        }
      }catch(e){if(!signal.aborted)setError(String(e))}
      finally{if(!signal.aborted)setBusy(false)}
    },payer?0:250);
    return ()=>{clearTimeout(timer);controller.abort()};
  },[query,onlyOpen,payer,mode,revision]);

  async function pdf(target:"preview"|"save"|"email"){
    if(!report?.rows.length||busy||output)return;
    setOutput(true);setError("");
    try{
      const data=await invoke<Output>("statementPdf",{payerId:payer,mode,target,revision:report.revision});
      if(data.base64){
        const bytes=Uint8Array.from(atob(data.base64),c=>c.charCodeAt(0));
        setPreview({url:URL.createObjectURL(new Blob([bytes],{type:"application/pdf"})),name:data.name||"Rozrachunki.pdf"});
      }
    }catch(e){setError(String(e))}
    finally{setOutput(false)}
  }
  const first=report?.rows[0];
  const disabled=!first||busy||output;
  return <section style={{overflow:"auto",padding:16,flex:1,minHeight:0}}>
    <Space orientation="vertical" size="middle" style={{width:"100%"}}>
      <Typography.Text type="secondary">Nierozliczone należności w PLN, w tym wpisy ręczne i częściowo opłacone faktury. Kwoty uwzględniają rozliczone wpłaty.</Typography.Text>
      <Space wrap>
        <Input allowClear maxLength={100} style={{width:285}} placeholder="Nazwa, symbol, adres lub dokument" value={query} disabled={output}
          onChange={e=>{setQuery(e.target.value);setPayer(undefined);setPayers([]);setReport(undefined)}}/>
        <Checkbox checked={onlyOpen} disabled={output} onChange={e=>{
          setOnlyOpen(e.target.checked);setPayer(undefined);setPayers([]);setReport(undefined);
        }}>Tylko z otwartymi należnościami</Checkbox>
        <Select<number> style={{width:340}} placeholder="Wybierz płatnika" allowClear value={payer} loading={busy} disabled={output}
          options={payers.map(p=>({value:p.id,label:p.name+" · "+(p.symbol||("ID "+p.id))}))}
          onChange={id=>{setPayer(id);setReport(undefined)}}/>
        <Select style={{width:215}} value={mode} disabled={output} onChange={v=>{setMode(v);setReport(undefined)}}
          options={[{value:"all",label:"Wszystkie otwarte"},{value:"late",label:"Po terminie"},{value:"current",label:"Termin dziś lub później"}]}/>
        <Button disabled={output} loading={busy} onClick={()=>setRevision(v=>v+1)}>Odśwież</Button>
      </Space>
      {error&&<Alert type="error" showIcon title={error}/>}
      {!payer&&!busy&&!error&&<Typography.Text>{payers.length?"Liczba kontrahentów: "+payers.length+". Wybierz płatnika.":"Brak kontrahentów spełniających kryteria."}</Typography.Text>}
      {report&&!first&&<Alert type="info" title="Brak otwartych pozycji w wybranym zakresie."/>}
      {report&&first&&<>
        <Typography.Text strong>{payers.find(p=>p.id===payer)?.name||first.payer} · {first.address} · {report.recipient||"Uzupełnij adres w programie pocztowym"}</Typography.Text>
        <Space wrap size="large">
          <Typography.Title level={4} style={{margin:0}}>Razem {money(report.total)}</Typography.Title>
          <Typography.Text strong type={report.overdue>0?"warning":undefined}>W tym po terminie {money(report.overdue)}</Typography.Text>
          <Button disabled={disabled} onClick={()=>pdf("preview")}>Podgląd PDF</Button>
          <Button disabled={disabled} onClick={()=>pdf("save")}>Zapisz PDF</Button>
          <Button type="primary" disabled={disabled} onClick={()=>pdf("email")}>Przygotuj e-mail z PDF</Button>
          {output&&<Spin/>}
        </Space>
        <Table<Row> rowKey="id" size="small" dataSource={report.rows} pagination={{pageSize:25,showSizeChanger:false}}
          columns={[
            {title:"Data powstania",dataIndex:"created"},
            {title:"Dokument",dataIndex:"number"},
            {title:"Termin płatności",render:(_,r)=><Typography.Text type={r.late?"warning":undefined}>{r.due||"—"}{r.late?" · po terminie":""}</Typography.Text>},
            {title:"Dni spóźnienia",align:"right",render:(_,r)=>r.due?r.daysLate:"—"},
            {title:"Pierwotnie",align:"right",dataIndex:"original",render:money},
            {title:"Pozostało",align:"right",dataIndex:"remaining",render:money}
          ]}/>
      </>}
    </Space>
    <Modal open={!!preview} width="88vw" footer={null} title="Informacja o stanie rozrachunków" onCancel={()=>setPreview(undefined)}>
      {preview&&<div style={{height:"75vh"}}><Suspense fallback={<Spin/>}><Viewer url={preview.url} name={preview.name}/></Suspense></div>}
    </Modal>
  </section>;
}
