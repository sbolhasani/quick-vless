// An isolated compatibility probe; run through run.sh, not the app build.
package main

import (
    "context"
    "encoding/json"
    "fmt"
    "net"
    "os"
    "os/exec"
    "path/filepath"
    "reflect"
    "strings"
    "time"

    routing "github.com/xtls/xray-core/app/router/command"
    "github.com/xtls/xray-core/common/geodata"
    "github.com/xtls/xray-core/common/serial"
    "github.com/xtls/xray-core/infra/conf"
    "google.golang.org/grpc"
    "google.golang.org/grpc/credentials/insecure"
    "google.golang.org/protobuf/proto"
)

const user = "00000000-0000-4000-8000-000000000001:00000000-0000-4000-8000-000000000002@restricted"
const defaultUser = "00000000-0000-4000-8000-000000000003:00000000-0000-4000-8000-000000000004@default"

type object = map[string]any

func check(err error) {
    if err != nil { panic(err) }
}

func writeJSON(path string, value any) {
    data, err := json.Marshal(value); check(err)
    check(os.WriteFile(path, data, 0600))
}

func writeDAT(path string, value proto.Message) {
    data, err := proto.Marshal(value); check(err)
    check(os.WriteFile(path, data, 0600))
}

func fixture(dir, generation, domain string, ip byte) {
    writeDAT(filepath.Join(dir, "site."+generation+".dat"), &geodata.GeoSiteList{
        Entry: []*geodata.GeoSite{{Code:"SPIKE", Domain:[]*geodata.Domain{{Type:geodata.Domain_Full, Value:domain}}}},
    })
    writeDAT(filepath.Join(dir, "ip."+generation+".dat"), &geodata.GeoIPList{
        Entry: []*geodata.GeoIP{{Code:"SPIKE", Cidr:[]*geodata.CIDR{{Ip:[]byte{192,0,2,ip}, Prefix:32}}}},
    })
}

func rule(tag, inbound, outbound, identity string, match object) object {
    r := object{"type":"field", "ruleTag":tag, "inboundTag":[]string{inbound}, "outboundTag":outbound}
    if identity != "" { r["user"] = []string{identity} }
    for k,v := range match { r[k]=v }
    return r
}

func rules(generation string) []object {
    const restricted = "regexp:^[0-9a-f-]+:[0-9a-f-]+@restricted$"
    const def = "regexp:^[0-9a-f-]+:[0-9a-f-]+@default$"
    return []object{
        rule("system-api","api","api","",nil),
        rule("restricted-domain","vless-in","block",restricted,object{"domain":[]string{"ext:site."+generation+".dat:SPIKE"}}),
        rule("restricted-ip","vless-in","block",restricted,object{"ip":[]string{"ext:ip."+generation+".dat:SPIKE"}}),
        rule("restricted-fallback","vless-in","direct",restricted,nil),
        rule("default-fallback","vless-in","direct",def,nil),
        rule("unknown","vless-in","block","",nil),
    }
}

func freePort() int {
    l, err := net.Listen("tcp","127.0.0.1:0"); check(err)
    port := l.Addr().(*net.TCPAddr).Port
    check(l.Close())
    return port
}

func replace(client routing.RoutingServiceClient, table []object) error {
    data, err := json.Marshal(object{"domainStrategy":"IPOnDemand","rules":table})
    if err != nil { return err }
    var cfg conf.RouterConfig
    if err = json.Unmarshal(data,&cfg); err != nil { return err }
    built, err := cfg.Build()
    if err != nil { return err }
    ctx,cancel := context.WithTimeout(context.Background(),10*time.Second); defer cancel()
    _,err = client.AddRule(ctx,&routing.AddRuleRequest{Config:serial.ToTypedMessage(built),ShouldAppend:false})
    return err
}

func list(client routing.RoutingServiceClient) ([]string,error) {
    ctx,cancel := context.WithTimeout(context.Background(),time.Second); defer cancel()
    result,err := client.ListRule(ctx,&routing.ListRuleRequest{})
    if err != nil { return nil,err }
    tags := make([]string,0,len(result.Rules))
    for _,r := range result.Rules { tags=append(tags,r.RuleTag) }
    return tags,nil
}

func assertTable(client routing.RoutingServiceClient) {
    tags,err := list(client); check(err)
    expected:=[]string{"system-api","restricted-domain","restricted-ip","restricted-fallback","default-fallback","unknown"}
    if !reflect.DeepEqual(tags,expected) { panic(fmt.Sprintf("unexpected rule tags: %v",tags)) }
}

func route(client routing.RoutingServiceClient, inbound, identity, domain string, ip byte, expected string) {
    ctx,cancel:=context.WithTimeout(context.Background(),5*time.Second); defer cancel()
    result,err:=client.TestRoute(ctx,&routing.TestRouteRequest{
        RoutingContext:&routing.RoutingContext{
            InboundTag:inbound, User:identity, TargetDomain:domain,
            TargetIPs:[][]byte{{192,0,2,ip}}, TargetPort:443,
        },
    })
    check(err)
    if result.OutboundTag!=expected { panic(fmt.Sprintf("route %s / %d: expected %s, got %s",domain,ip,expected,result.OutboundTag)) }
}

func assertGeneration(client routing.RoutingServiceClient, oldBlocked bool) {
    a,b:="block","direct"
    if !oldBlocked { a,b=b,a }
    route(client,"vless-in",user,"old.invalid",99,a)
    route(client,"vless-in",user,"new.invalid",99,b)
    route(client,"vless-in",user,"",10,a)
    route(client,"vless-in",user,"",20,b)
    route(client,"vless-in",defaultUser,"old.invalid",10,"direct")
    route(client,"vless-in",user+"-suffix","old.invalid",10,"block")
    route(client,"vless-in","","",99,"block")
    route(client,"api","","",99,"api")
}

func main() {
    if len(os.Args)!=2 { panic("usage: probe <xray binary>") }
    binary:=os.Args[1]
    dir,err:=os.MkdirTemp("","routing-spike-");check(err);defer os.RemoveAll(dir)
    check(os.Setenv("XRAY_LOCATION_ASSET",dir))
    fixture(dir,"old","old.invalid",10)
    fixture(dir,"new","new.invalid",20)
    apiPort:=freePort()
    vlessPort:=freePort()
    if vlessPort==apiPort { panic("port allocation collision; rerun") }
    config:=object{
        "log":object{"loglevel":"warning"},
        "api":object{"tag":"api","services":[]string{"RoutingService","HandlerService","StatsService"}},
        "inbounds":[]object{
            {"tag":"api","listen":"127.0.0.1","port":apiPort,"protocol":"dokodemo-door","settings":object{"address":"127.0.0.1"}},
            {"tag":"vless-in","listen":"127.0.0.1","port":vlessPort,"protocol":"vless",
             "settings":object{"decryption":"none","clients":[]object{{"id":"00000000-0000-4000-8000-000000000002","email":user}}},
             "sniffing":object{"enabled":true,"routeOnly":true,"destOverride":[]string{"http","tls","quic"},"metadataOnly":false}},
        },
        "outbounds":[]object{{"tag":"direct","protocol":"freedom"},{"tag":"block","protocol":"blackhole"}},
        "routing":object{"domainStrategy":"IPOnDemand","rules":rules("old")},
    }
    path:=filepath.Join(dir,"config.json");writeJSON(path,config)
    test:=exec.Command(binary,"run","-test","-config",path)
    if output,err:=test.CombinedOutput();err!=nil { panic(fmt.Sprintf("config test: %v: %s",err,output)) }
    cmd:=exec.Command(binary,"run","-config",path)
    cmd.Stdout=os.Stdout;cmd.Stderr=os.Stderr
    check(cmd.Start())
    defer func(){ _=cmd.Process.Kill();_=cmd.Wait() }()
    conn,err:=grpc.NewClient(fmt.Sprintf("127.0.0.1:%d",apiPort),grpc.WithTransportCredentials(insecure.NewCredentials()));check(err)
    defer conn.Close()
    client:=routing.NewRoutingServiceClient(conn)
    deadline:=time.Now().Add(15*time.Second)
    for {
        if _,err=list(client);err==nil { break }
        if time.Now().After(deadline) { check(err) }
        time.Sleep(100*time.Millisecond)
    }
    assertTable(client)
    assertGeneration(client,true)
    check(replace(client,rules("new")))
    assertTable(client)
    assertGeneration(client,false)
    invalid:=append(rules("old"),rules("old")[0])
    if err=replace(client,invalid);err==nil { panic("duplicate ruleTag accepted") }
    assertTable(client)
    assertGeneration(client,false)
    check(replace(client,rules("old")))
    assertTable(client)
    assertGeneration(client,true)
    status,err:=os.ReadFile(fmt.Sprintf("/proc/%d/status",cmd.Process.Pid));check(err)
    for _,line:=range strings.Split(string(status),"\n") {
        if strings.HasPrefix(line,"VmHWM:") || strings.HasPrefix(line,"VmRSS:") { fmt.Println(line) }
    }
    fmt.Printf("PASS: synthetic route probes, replace and rollback; Xray PID %d\n",cmd.Process.Pid)
}
