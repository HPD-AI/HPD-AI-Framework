"""A small web shop in Chrome: serves the page to the browser it starts, and writes the orders placed to a JSON file."""
import http.server, json, os, subprocess, sys, threading

state_path = sys.argv[1]
state = {"orders": []}

PAGE = """<!doctype html><html lang="en"><head><meta charset="utf-8"><title>Tea Shop</title><style>
body{font:16px sans-serif;margin:2em;max-width:46em} .product{border:1px solid #ccc;padding:1em;margin:.5em 0}
label{display:block;margin:.6em 0} [role=listbox]{border:1px solid #888;list-style:none;padding:0;width:12em} [role=option]{padding:.4em;cursor:pointer}
dialog{border:1px solid #444}</style></head><body>
<h1>Tea Shop</h1><main id="list"><h2>Products</h2></main>
<form id="order" hidden><h2>Order: <span id="what"></span></h2>
<label>Quantity <input id="qty" type="number" min="1" value="1"></label>
<label>Size <select id="size"><option>Small</option><option>Medium</option><option>Large</option></select></label>
<div>City <button type="button" id="city" aria-haspopup="listbox" aria-expanded="false" aria-label="City">Choose a city</button>
<ul role="listbox" id="cities" aria-label="Cities" hidden></ul></div>
<label>Delivery date <input id="date" type="date"></label>
<label><input id="gift" type="checkbox"> Gift wrap</label>
<button>Review order</button></form>
<dialog id="review"><h2>Review</h2><p id="summary"></p><button id="place">Place order</button> <button id="back">Back</button></dialog>
<p id="done" role="status"></p>
<script>
const $=id=>document.getElementById(id); let product, city="";
for(const p of ["Black tea","Green tea","Mint tea","Rooibos","Oolong","White tea"]){
  const d=document.createElement("div"); d.className="product"; d.innerHTML=`<h3>${p}</h3>`;
  const b=document.createElement("button"); b.textContent="Order"; b.onclick=()=>{product=p;$("what").textContent=p;$("list").hidden=true;$("order").hidden=false}; d.append(b); $("list").append(d)}
for(const c of ["Berlin","Lagos","Lisbon","London","Lyon","Porto"]){
  const o=document.createElement("li"); o.setAttribute("role","option"); o.textContent=c;
  o.onclick=()=>{city=c;$("city").textContent=c;$("city").setAttribute("aria-label","City: "+c);$("cities").hidden=true;$("city").setAttribute("aria-expanded","false")}; $("cities").append(o)}
$("city").onclick=()=>{$("cities").hidden=!$("cities").hidden;$("city").setAttribute("aria-expanded",String(!$("cities").hidden))};
const order=()=>({product,quantity:+$("qty").value,size:$("size").value,city,date:$("date").value,gift:$("gift").checked});
$("order").onsubmit=e=>{e.preventDefault(); const o=order();
  if(!o.city||!o.date){$("done").textContent="Choose a city and a delivery date.";return}
  $("done").textContent=""; $("summary").textContent=`${o.quantity} x ${o.product}, ${o.size}, to ${o.city} on ${o.date}${o.gift?", gift wrapped":""}`; $("review").showModal()};
$("back").onclick=()=>$("review").close();
$("place").onclick=async()=>{await fetch("/order",{method:"POST",body:JSON.stringify(order())});$("review").close();$("order").hidden=true;$("done").textContent="Order placed. Thank you!"};
</script></body></html>"""


def save():
    with open(state_path + ".tmp", "w") as f:
        json.dump(state, f)
    os.replace(state_path + ".tmp", state_path)


class Shop(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def answer(self, body, kind):
        self.send_response(200)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        self.answer(PAGE.encode(), "text/html; charset=utf-8")

    def do_POST(self):
        state["orders"].append(json.loads(self.rfile.read(int(self.headers["Content-Length"]))))
        save()
        self.answer(b"{}", "application/json")


save()
server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Shop)
threading.Thread(target=server.serve_forever, daemon=True).start()
# The unit is the sandbox: Chrome's own needs user namespaces inside it.
subprocess.run(["google-chrome", "--no-sandbox", "--disable-dev-shm-usage", "--disable-gpu", "--no-first-run", "--password-store=basic", "--no-default-browser-check",
                "--force-renderer-accessibility", "--user-data-dir=/tmp/shop-profile", "--window-size=1100,900",
                f"http://127.0.0.1:{server.server_port}/"])
