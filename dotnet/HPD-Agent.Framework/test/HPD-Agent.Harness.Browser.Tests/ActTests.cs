using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Steps on pages that are easily done wrong: what comes of them, and what they say came of them, which has to be the same in every browser.</summary>
public sealed class ActTests(ITestOutputHelper output)
{
    /// <param name="Steps">As a model writes them.</param>
    /// <param name="Effects">What each says, with the code of its error.</param>
    /// <param name="Log">What the page has seen, in <c>log</c>; * before what it ends with, ! before what must not be in it.</param>
    /// <param name="Says">Words that are in the answer.</param>
    /// <param name="Then">Runs in the page after the agent was shown it. REF(words) in the steps is the last ref in the line with these words, and ¦ ends a call.</param>
    private sealed record Case(string Name, string Html, string Steps, string Effects, string? Log = null, string? Says = null, string? Then = null, int Wait = 0);

    private const string Log = "<script>var log=[];const L=x=>log.push(x)</script>";
    private static string Click(string on) => $$"""{"step":"click","on":{{on}}}""";
    private static string Fill(string fields) => $$"""{"step":"fill","fields":[{{fields}}]}""";

    // By themselves, one after the other: they hold up whatever shares a process or the machine with them.
    private static readonly string[] Alone = ["a big page that moves while it is looked at", "a page that never comes back"];

    private static readonly Case[] Cases =
    [
        // ------------------------------------------------ pressing
        new("a button", "<button onclick=\"L('go');this.after('Done')\">Go</button>", Click("""{"name":"Go"}"""), "confirmed", "go"),
        new("a dead button", "<button>Go</button><p>Words</p>", Click("""{"name":"Go"}"""), "suspected_noop"),
        new("a dead button beside a clock", "<button>Go</button><p id=c>0</p><script>setInterval(()=>c.textContent=+c.textContent+1,400)</script>", """{"step":"click","on":{"name":"Go"}},{"step":"click","on":{"name":"Go"}}""", "suspected_noop|suspected_noop"),
        new("a dead button beside a slow clock", "<button>Go</button><p id=c>0</p><script>setInterval(()=>c.textContent=+c.textContent+1,1000)</script>", Click("""{"name":"Go"}"""), "suspected_noop"),
        new("a button that only looks pressed", "<style>.on{background:red}</style><button onclick=\"this.classList.toggle('on')\">Like</button>", Click("""{"name":"Like"}"""), "unverifiable"),
        new("something late", "<button onclick=\"setTimeout(()=>{L('late');document.body.append('Here')},250)\">Go</button>", Click("""{"name":"Go"}"""), "confirmed", "late"),
        new("a disabled one", "<button disabled>Pay</button>", Click("""{"name":"Pay"}"""), "refused element_disabled"),
        new("one in a disabled group", "<fieldset disabled><button>Pay</button></fieldset>", Click("""{"name":"Pay"}"""), "refused element_disabled"),
        new("a covered one", "<button onclick=\"L('no')\">Pay</button><div style='position:fixed;inset:0;background:#fff8'>Cookies <button>Accept</button></div>", Click("""{"name":"Pay"}"""), "refused element_covered", "", "Accept"),
        new("one that is half covered", "<button style='width:300px;height:40px' onclick=\"L('yes')\">Pay</button><div style='position:fixed;left:0;top:0;width:200px;height:100px;background:#eee'>Chat</div>", Click("""{"name":"Pay"}"""), "suspected_noop", "yes"),
        new("one that lets its cover through", "<button onclick=\"L('yes');this.after('ok')\">Pay</button><div style='position:fixed;inset:0;pointer-events:none'></div>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("under its own after", "<style>button{position:relative}button::after{content:'';position:absolute;inset:0}</style><button onclick=\"L('yes');this.after('ok')\">Pay</button>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("far below", "<div style='height:3000px'></div><button onclick=\"L('yes');this.after('ok')\">Pay</button>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("in a box that scrolls, under a bar that stays", "<div style='height:200px;overflow:auto'><div style='position:sticky;top:0;height:60px;background:#eee'>Bar</div><div style='height:900px'></div><button onclick=\"L('yes');this.after('ok')\">Pay</button><div style='height:900px'></div></div>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("one that moves and comes to rest", "<style>@keyframes m{from{transform:translateX(0)}to{transform:translateX(300px)}}button{animation:m .4s linear forwards}</style><button onclick=\"L('yes');this.after('ok')\">Pay</button>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("one that never stands still", "<style>@keyframes m{from{transform:translateX(0)}to{transform:translateX(300px)}}button{animation:m .5s linear infinite alternate}</style><button onclick=\"L('yes')\">Pay</button>", Click("""{"name":"Pay"}"""), "*"),                  // a tab that draws few pictures catches it at times
        new("one that beats", "<style>@keyframes m{from{transform:scale(1)}to{transform:scale(1.06)}}button{animation:m .5s linear infinite alternate}</style><button onclick=\"L('yes');this.after('ok')\">Pay</button>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("a link over two lines", "<div style='width:130px;font:16px monospace'>aaaaaaa <a href='#x' onclick=\"L('yes')\">bbbb cccccccccc</a> dddd</div>", Click("""{"role":"link"}"""), "*", "yes"),
        new("a card with a button in it", "<div onclick=\"if(event.target.tagName!='BUTTON'){L('card');this.append('ok')}\" style='cursor:pointer;width:300px;height:80px' role=button aria-label=Card><button style='width:180px;height:50px;margin:15px 60px' onclick=\"L('inner')\">Buy</button></div>", Click("""{"name":"Card"}"""), "confirmed", "card"),
        new("two clicks", "<button ondblclick=\"L('two');this.after('ok')\" onclick=\"L('one')\">Go</button>", """{"step":"click","on":{"name":"Go"},"count":2}""", "confirmed", "one,one,two"),
        new("with shift held", "<button onclick=\"L(event.shiftKey+'');this.after('ok')\">Go</button>", """{"step":"click","on":{"name":"Go"},"modifiers":["shift"]},{"step":"click","on":{"name":"Go"}}""", "confirmed|confirmed", "true,false"),
        new("the right button", "<button oncontextmenu=\"L('menu');this.after('ok');return false\">Go</button>", """{"step":"click","on":{"name":"Go"},"button":"right"}""", "confirmed", "menu"),
        new("in a frame", "<iframe style='border:7px solid;padding:5px;margin:20px' srcdoc=\"<button onclick='this.after(1)'>Go</button>\"></iframe>", Click("""{"name":"Go"}"""), "confirmed"),
        new("in a frame at half its size", "<iframe width=600 height=400 style='transform:scale(.5);transform-origin:0 0;border:9px solid' srcdoc=\"<div style='height:200px'></div><button style='margin-left:300px' onclick='this.after(1)'>Go</button>\"></iframe>", Click("""{"name":"Go"}"""), "confirmed"),
        new("in a covered frame", "<iframe srcdoc=\"<button onclick='this.after(1)'>Go</button>\"></iframe><div style='position:fixed;inset:0;background:#fff8'>Banner</div>", Click("""{"name":"Go"}"""), "refused element_covered"),
        new("one that takes its own frame away", "<iframe id=f srcdoc=\"<button onclick='parent.f.remove()'>Close</button>\"></iframe><p>Rest</p>", Click("""{"name":"Close"}"""), "confirmed"),
        new("in a shadow", "<div id=h></div><script>h.attachShadow({mode:'open'}).innerHTML='<button>Go</button>';h.shadowRoot.querySelector('button').onclick=()=>{L('yes');h.shadowRoot.append('ok')}</script>", Click("""{"name":"Go"}"""), "confirmed", "yes"),
        new("one that asks", "<button onclick=\"L(confirm('Sure?')+'');this.after('ok')\">Del</button>", """{"step":"click","on":{"name":"Del"}},{"step":"answerDialog","accept":true}""", "confirmed|confirmed", "true", "Sure?"),
        new("one that asks, and the next step does not answer", "<button onclick=\"confirm('Sure?')\">Del</button>", """{"step":"click","on":{"name":"Del"},"modifiers":["shift"]},{"step":"click","on":{"name":"Del"}}""", "confirmed|refused dialog_open", null, "Sure?"),
        new("one that says something", "<button onclick=\"alert('Saved');this.after('ok')\">Save</button>", Click("""{"name":"Save"}"""), "confirmed", null, "Saved"),
        new("one that opens a tab", "<a target=_blank href='data:text/html,<title>Other</title><p>There</p>'>x</a><button onclick=\"window.open('about:blank').document.write('<title>Other</title><button>In</button>')\">Open</button>", """{"step":"click","on":{"name":"Open"}},{"step":"click","on":{"name":"In"}}""", "confirmed|suspected_noop", null, "tab_opened"),
        new("a menu", "<button aria-expanded=false onclick=\"this.ariaExpanded='true'\">Menu</button>", Click("""{"name":"Menu"}"""), "confirmed", null, "\"expanded\":true"),
        new("one that is late", "<script>setTimeout(()=>document.body.insertAdjacentHTML('beforeend','<button onclick=\"this.after(1)\">Late</button>'),700)</script>", Click("""{"name":"Late"}"""), "confirmed"),
        new("one that is not there", "<p>x</p>", Click("""{"name":"Nope"}"""), "refused not_found"),
        new("the list ends", "<button onclick=\"L('A')\">A</button>", """{"step":"click","on":{"name":"Nope"}},{"step":"click","on":{"name":"A"}},{"step":"click","on":{"name":"A"}}""", "refused not_found|not_run|not_run", ""),
        new("a button called as its form", "<form aria-label=Login onsubmit='return false'><h2>Login</h2><button onclick=\"L('yes');this.after('ok')\">Login</button></form>", Click("""{"name":"Login"}"""), "confirmed", "yes"),
        new("one that is nearly there", "<button>Add to basket</button>", Click("""{"role":"link","name":"Add to basket"}"""), "refused not_found", null, "\"role\":\"button\",\"name\":\"Add to basket\""),

        // ------------------------------------------------ boxes
        new("a box", "<label><input type=checkbox onchange=\"L(this.checked)\"> Terms</label>", Fill("""{"on":{"name":"Terms"},"checked":true}"""), "confirmed", "true"),
        new("one that is ticked already, and off", "<label><input type=checkbox checked disabled> Terms</label>", Fill("""{"on":{"name":"Terms"},"checked":true}"""), "confirmed"),
        new("a box the page draws itself", "<label><input type=checkbox style='position:absolute;opacity:0;width:1px;height:1px' onchange=\"L(this.checked)\"><span>I read the <a href='/terms'>terms and conditions that are long</a> and agree</span></label>", Fill("""{"on":{"role":"checkbox"},"checked":true}"""), "confirmed", "true"),
        new("a hidden box behind its label", "<input type=checkbox id=q style='display:none' onchange=\"L(this.checked)\"><label for=q>Gift</label>", Fill("""{"on":{"name":"Gift"},"checked":true}"""), "confirmed", "true"),
        new("a box that says no", "<label><input type=checkbox onclick=\"event.preventDefault()\"> Terms</label>", Fill("""{"on":{"name":"Terms"},"checked":true}"""), "suspected_noop no_change"),
        new("a switch", "<div role=switch aria-checked=false tabindex=0 onclick=\"this.ariaChecked=this.ariaChecked!='true'\" style='width:40px;height:20px'>Wifi</div>", Fill("""{"on":{"name":"Wifi"},"checked":true}"""), "confirmed"),
        new("a radio button", "<label><input type=radio name=r value=a checked>A</label><label><input type=radio name=r value=b onchange=\"L('b')\">B</label>", Fill("""{"on":{"name":"B"},"checked":true}"""), "confirmed", "b"),
        new("a radio button cannot be cleared", "<label><input type=radio checked>A</label>", Fill("""{"on":{"name":"A"},"checked":false}"""), "refused action_unsupported"),

        // ------------------------------------------------ fields
        new("a field with something in it", "<label>Mail <input value=old@x.org oninput=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Mail"},"value":"ada@example.com"}"""), "confirmed", "*ada@example.com"),
        new("cleared", "<label>Mail <input value=old onchange=\"\"></label><button onclick=\"L('['+document.querySelector('input').value+']')\">x</button>", Fill("""{"on":{"name":"Mail"},"value":""}""") + "," + Click("""{"name":"x"}"""), "confirmed|suspected_noop", "[]"),
        new("the last letter is a key", "<label>Q <input onkeydown=\"L(event.key)\"></label>", Fill("""{"on":{"name":"Q"},"value":"abc"}"""), "confirmed", "a,b,c"),
        new("letters that no keyboard has", "<label>Q <input onchange=\"\" oninput=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Q"},"value":"naïve 東京 🎉"}"""), "confirmed", "*naïve 東京 🎉"),
        new("a field that takes few letters", "<label>Code <input maxlength=4></label>", Fill("""{"on":{"name":"Code"},"value":"123456"}"""), "confirmed", null, "\"got\":\"1234\""),
        new("a field that writes its own way", "<label>Phone <input oninput=\"this.value=this.value.replace(/[^0-9]/g,'').replace(/(...)(?=.)/g,'$1 ')\"></label>", Fill("""{"on":{"name":"Phone"},"value":"0201234567"}"""), "confirmed", null, "020 123 456 7"),
        new("a field that takes nothing", "<label>N <input onkeydown=\"return false\" onbeforeinput=\"event.preventDefault()\"></label>", Fill("""{"on":{"name":"N"},"value":"5"}"""), "suspected_noop no_change"),
        new("a field to be read only", "<label>N <input readonly value=7></label>", Fill("""{"on":{"name":"N"},"value":"5"}"""), "unverifiable not_editable"),
        new("a field that opens another", "<label>To <input readonly onclick=\"d.hidden=false;s.focus()\"></label><div id=d hidden><input id=s aria-label='Where to?' oninput=\"L(this.value)\"></div>", Fill("""{"on":{"name":"To"},"value":"Accra"}"""), "confirmed", "*Accra", "Where to?"),
        new("several lines", "<label>Text <textarea></textarea></label><button onclick=\"L(JSON.stringify(document.querySelector('textarea').value))\">x</button>", Fill("""{"on":{"name":"Text"},"value":"One\nTwo"}""") + "," + Click("""{"name":"x"}"""), "confirmed|suspected_noop", "\"One\\nTwo\""),
        new("several lines in a field of one", "<form onsubmit=\"L('sent')\"><label>Text <input></label></form>", Fill("""{"on":{"name":"Text"},"value":"One\nTwo"}"""), "refused text_dropped", ""),
        new("an editor", "<div contenteditable role=textbox aria-label=Note><p>Old <b>words</b></p></div>", Fill("""{"on":{"name":"Note"},"value":"New"}"""), "confirmed"),
        new("a secret field", "<label>Pw <input type=password></label>", Fill("""{"on":{"name":"Pw"},"value":"hunter2"}"""), "confirmed"),
        new("a date", "<label>Day <input type=date onchange=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Day"},"value":"2027-03-14"}"""), "confirmed", "2027-03-14"),
        new("a wrong date", "<label>Day <input type=date value=2026-01-01 onchange=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Day"},"value":"14 March"}"""), "refused text_dropped", "", "2027-03-14"),
        new("a date that is too early", "<label>Day <input type=date min=2027-01-01 onchange=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Day"},"value":"2020-03-14"}"""), "refused text_dropped", "", "2027-01-01"),
        new("a list", "<label>Land <select onchange=\"L(this.value)\"><option value=fr>France<option value=gh>Ghana</select></label>", Fill("""{"on":{"name":"Land"},"value":"Ghana"}"""), "confirmed", "gh"),
        new("a list without it", "<label>Land <select><option>France<option>Ghana</select></label>", Fill("""{"on":{"name":"Land"},"value":"Togo"}"""), "refused option_not_found", null, "\\\"Ghana\\\""),
        new("a list with two that fit", "<label>Land <select><option>Guinea<option>Guinea-Bissau<option>Gambia</select></label>", Fill("""{"on":{"name":"Land"},"value":"G"}"""), "refused ambiguous_target"),
        new("several of a list", "<label>C <select multiple onchange=\"L([...this.selectedOptions].map(o=>o.value).join('+'))\"><option>Red<option>Green<option>Blue</select></label>", Fill("""{"on":{"name":"C"},"values":["Red","Blue"]}"""), "confirmed", "Red+Blue"),
        new("a list of the page's own", "<button aria-haspopup=listbox aria-expanded=false aria-controls=l aria-label=Size onclick=\"l.hidden=false;this.ariaExpanded='true'\">M</button><ul id=l role=listbox hidden><li role=option onclick=\"L('S')\">Small<li role=option onclick=\"L('L');l.hidden=true\">Large</ul>", Fill("""{"on":{"name":"Size"},"value":"Large"}"""), "confirmed", "L"),
        new("suggestions", "<label>From <input role=combobox aria-expanded=false aria-controls=s oninput=\"s.hidden=false;this.ariaExpanded='true'\"></label><ul id=s role=listbox hidden><li role=option>Accra, all airports<li role=option>Accra Kotoka</ul><button>Search</button>",
            Fill("""{"on":{"name":"From"},"value":"Accra"}""") + "," + Click("""{"name":"Search"}"""), "partial suggestions_open|not_run", null, "Accra Kotoka"),
        new("a form that stops halfway", "<label>A <input></label><label>B <select><option>x</select></label><label>C <input></label>", Fill("""{"on":{"name":"A"},"value":"1"},{"on":{"name":"B"},"value":"y"},{"on":{"name":"C"},"value":"1"}"""), "partial option_not_found", null, "not_run"),
        new("one field changes another", "<label>A <input></label><label>B <input onblur=\"\" oninput=\"document.querySelector('input').value='changed'\"></label>", Fill("""{"on":{"name":"A"},"value":"1"},{"on":{"name":"B"},"value":"2"}"""), "confirmed", null, "changed"),
        new("one of two forms", "<section aria-label=Home><label>City <input></label></section><section aria-label=Work><label>City <input oninput=\"L('work')\"></label></section>", """{"step":"fill","in":{"name":"Work"},"fields":[{"on":{"name":"City"},"value":"X"}]}""", "confirmed", "*work"),

        // ------------------------------------------------ typing
        new("typed after what is there", "<label>Q <input value=red oninput=\"\"></label>", """{"step":"type","on":{"name":"Q"},"text":" mug"}""", "confirmed"),
        new("typed in its place, and sent", "<form onsubmit=\"L(this.q.value);this.after('Results');return false\"><input name=q aria-label=Q value=red></form>", """{"step":"type","on":{"name":"Q"},"text":"blue","keys":"enter","replace":true}""", "confirmed", "blue"),
        new("all chosen and written over", "<label>Q <input value=red oninput=\"L(this.value)\"></label>", """{"step":"type","on":{"name":"Q"},"keys":"primary+a"},{"step":"type","text":"x"}""", "*|confirmed", "*x"),
        new("nobody has the keyboard", "<input>", """{"step":"type","text":"x"}""", "refused focus_unproven"),
        new("escape", "<div id=d role=dialog>Hi</div><script>onkeydown=e=>{if(e.key=='Escape'){L('esc');d.remove()}}</script>", """{"step":"type","keys":"escape"}""", "confirmed", "esc"),
        new("a key with a modifier", "<script>onkeydown=e=>{if(e.key=='K'&&e.shiftKey&&e.ctrlKey){L('yes');document.body.append('ok')}}</script><p>x</p>", """{"step":"type","keys":"ctrl+shift+k"}""", "confirmed", "yes"),
        new("in a frame's field", "<iframe srcdoc=\"<input aria-label=Card>\"></iframe>", """{"step":"type","on":{"name":"Card"},"text":"4242"}""", "confirmed"),
        new("a long text", "<label>T <textarea></textarea></label><button onclick=\"L(document.querySelector('textarea').value.length)\">n</button>", """{"step":"type","on":{"name":"T"},"text":"LONG"},{"step":"click","on":{"name":"n"}}""", "confirmed|suspected_noop", "3000"),

        // ------------------------------------------------ the page is at work while it is pressed and typed
        new("hover lays another button over it", "<style>.c{position:relative;width:300px;height:100px}.q{display:none;position:absolute;inset:0}.c:hover .q{display:block}</style><div class=c><a href='#mug' style='display:block;height:100px' onclick=\"L('mug')\">Blue mug</a><button class=q onclick=\"L('CART')\">Add to cart</button></div>", Click("""{"name":"Blue mug"}"""), "refused element_covered", ""),
        new("a row used again, with many equal words", "<ul><li><span>Ada Lovelace</span>, member since 2020, role admin, active <button onclick=\"L('deleted '+this.parentNode.firstChild.textContent)\">Delete</button><li><span>Eve Jones</span>, member since 2020, role admin, active <button>Delete</button></ul>", Click("""{"ref":"REF(Ada)","role":"button","name":"Delete"}"""), "refused stale_element", "", null, "document.querySelector('span').textContent='Bob Smith'"),
        new("a row used again that is a plain div", "<div><div><span>Ada</span> <button onclick=\"L('deleted '+this.parentNode.firstChild.textContent)\">Delete</button></div><div><span>Eve</span> <button>Delete</button></div></div>", Click("""{"ref":"REF(Delete)","role":"button","name":"Delete"}"""), "refused stale_element", "", null, "document.querySelector('span').textContent='Bob'"),
        new("a list of the page's own in a row used again", "<ul><li><span>Ada</span> <button aria-haspopup=listbox aria-controls=l aria-label=Role onclick=\"l.hidden=false\">x</button><li><span>Eve</span></ul><ul id=l role=listbox hidden><li role=option onclick=\"L(document.querySelector('span').textContent);l.hidden=true\">Admin</ul>", Fill("""{"on":{"ref":"REF(Role)"},"value":"Admin"}"""), "refused stale_element", "", null, "document.querySelector('span').textContent='Mallory'"),
        new("a place of the same page that changes its rows", "<p>PAD</p><ul><li><span>Ada Lovelace, London</span> <button onclick=\"L('deleted '+this.previousElementSibling.textContent)\">Delete</button></ul><script>onhashchange=()=>document.querySelector('span').textContent='Bob Smith, Accra'</script>", """{"step":"navigate","to":"ADDRESS#b"},""" + Click("""{"ref":"REF(Ada)"}"""), "confirmed|refused stale_element", ""),
        new("in holds the longer word", "<ul><li>Ada<li>Adam <button onclick=\"L('deleted Adam')\">Delete</button></ul>", Click("""{"name":"Delete","in":{"text":"Ada"}}"""), "refused not_found", ""),
        new("a part of the name while the whole is on its way", "<button onclick=\"L('ALL')\">Delete all</button><script>setTimeout(()=>document.body.insertAdjacentHTML('beforeend','<button onclick=\"L(1)\">Delete</button>'),500)</script>", Click("""{"name":"Delete"}"""), "*", "1"),
        new("the whole name is hidden or no control", "<h2>Delete</h2><button onclick=\"L('ALL')\">Delete all</button>", Click("""{"name":"Delete"}"""), "refused ambiguous_target", ""),
        new("a text for a button", "<p>Amount</p><button onclick=\"L('PAID');this.after('Paid')\">Pay</button>", Fill("""{"on":{"name":"Pay"},"value":"5"}"""), "refused not_editable", ""),
        new("a field whose button has the shorter name", "<label>Search all of it <input oninput=\"L(this.value)\"></label><button>Search</button>", """{"step":"type","on":{"name":"Search"},"text":"x"}""", "confirmed", "x"),
        new("suggestions that come a little later", "<label>From <input id=i role=combobox aria-expanded=false aria-controls=l></label><ul id=l role=listbox hidden><li role=option>Accra<li role=option>Accra Airport</ul><script>i.oninput=()=>setTimeout(()=>{l.hidden=false;i.ariaExpanded='true'},400)</script>", Fill("""{"on":{"name":"From"},"value":"Accra"}"""), "partial suggestions_open", null, "Accra Airport"),
        new("a counter between its buttons", "<p>Passengers <button>−</button> <output id=n>1</output> <button onclick=\"n.textContent=+n.textContent+1\">+</button></p>", Click("""{"name":"+"}"""), "confirmed", null, "status b2: 2"),
        new("typed on a link", "<a href='#x' onclick=\"L('PRESSED')\">Country</a>", """{"step":"type","on":{"name":"Country"},"text":"Ghana"}""", "refused not_editable", ""),
        new("another list is open", "<ul role=listbox aria-label=Recent><li role=option onclick=\"L('WRONG');this.append('!')\">Large<li role=option>Tiny</ul><button aria-haspopup=listbox aria-label=Size onclick=\"l.hidden=false\">M</button><ul id=l role=listbox hidden><li role=option onclick=\"L('right');l.hidden=true\">Large</ul>", Fill("""{"on":{"name":"Size"},"value":"Large"}"""), "confirmed", "right"),
        new("one that is chosen already is taken away", "<button aria-haspopup=listbox aria-controls=l aria-label=Colours onclick=\"l.hidden=false\">x</button><ul id=l role=listbox aria-multiselectable=true hidden><li role=option aria-selected=true onclick=\"this.ariaSelected=this.ariaSelected!='true';L('Red '+this.ariaSelected)\">Red<li role=option aria-selected=false onclick=\"this.ariaSelected='true';L('Blue')\">Blue</ul>", Fill("""{"on":{"name":"Colours"},"values":["Red","Blue"]}"""), "confirmed", "Blue"),
        new("a dead choice of several", "<button aria-haspopup=listbox aria-controls=l aria-label=Colours onclick=\"l.hidden=false\">x</button><ul id=l role=listbox hidden><li role=option aria-selected=false>Red</ul>", Fill("""{"on":{"name":"Colours"},"values":["Red"]}"""), "suspected_noop"),
        new("several lines where enter sends", "<label>Message <textarea onkeydown=\"if(event.key=='Enter'&&!event.shiftKey){event.preventDefault();L('SENT '+this.value);this.value=''}\"></textarea></label>", Fill("""{"on":{"name":"Message"},"value":"Dear Ada\nyou are"}"""), "*", ""),
        new("a tab in the text", "<label>Code <textarea></textarea></label><label>Next <input oninput=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Code"},"value":"a\tbc"}"""), "*", ""),
        new("the keyboard goes elsewhere halfway", "<label>Name <input id=n oninput=\"if(this.value.length==3)document.getElementById('o').focus()\"></label><label>Amount <input id=o oninput=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Name"},"value":"Lovelace"}"""), "partial focus_unproven", ""),
        new("the keyboard goes to a button before enter", "<label>Code <input maxlength=4 oninput=\"if(this.value.length==4)d.focus()\"></label><button id=d onclick=\"L('DELETED')\">Delete</button>", """{"step":"type","on":{"name":"Code"},"text":"1234","keys":"enter"}""", "partial focus_unproven", ""),
        new("the keys go on in the next document", "<input aria-label=Q><script>if(window.name){document.querySelector('input').focus();document.querySelector('input').oninput=e=>L(e.target.value)}else document.querySelector('input').oninput=e=>{if(e.target.value.length==2){window.name='x';location.reload()}}</script>", """{"step":"type","on":{"name":"Q"},"text":"abcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyz"}""", "*", ""),
        new("a list whose options are open in the browser", "<label>Land <select><option>France<option>Ghana</select></label><p style='height:300px'></p><button onclick=\"L('go');this.after('ok')\">Go</button>", Click("""{"role":"combobox"}""") + "," + Click("""{"name":"Go"}"""), "*|confirmed", "go"),
        new("a frame that slides in", "<style>@keyframes m{from{transform:translateX(0)}to{transform:translateX(900px)}}iframe{animation:m 1s linear forwards}</style><script>addEventListener('message',e=>L(e.data))</script><iframe style='border:0;width:380px' srcdoc=\"<style>button{width:60px;height:40px;margin:0;padding:0}</style><script>for(const n of ['A1','B2','C3','D4','E5'])document.write('<button onclick=parent.postMessage(this.textContent,String.fromCharCode(42))>'+n+'</button>')</script>\"></iframe>", Click("""{"name":"C3"}"""), "*", "C3"),
        new("a frame drawn elsewhere than it is laid out", "<style>@keyframes m{from{transform:translateX(0)}to{transform:translateX(900px)}}iframe{transform:translateX(900px)}</style><script>addEventListener('message',e=>L(e.data))</script><iframe style='border:0;width:380px' srcdoc=\"<style>button{width:60px;height:40px;margin:0;padding:0}</style><script>for(const n of ['A1','B2','C3','D4','E5'])document.write('<button onclick=parent.postMessage(this.textContent,String.fromCharCode(42))>'+n+'</button>')</script>\"></iframe>", Click("""{"name":"C3"}"""), "*", "C3"),
        new("as on a phone, without a word of it in the page", "<div style='width:980px;height:200px'><button style='margin-left:600px;width:80px;height:30px' onclick=\"L('yes');this.after('ok')\">Pay</button><button onclick=\"L('NO')\" style='width:80px'>Other</button></div>", """{"step":"navigate","size":{"width":390,"height":844,"phone":true}},""" + Click("""{"name":"Pay"}"""), "*|confirmed", "yes"),
        new("in the middle of a choice is its cross", "<div role=listbox><div role=option style='width:200px;text-align:center'><span onclick=\"event.stopPropagation();L('REMOVED')\" style='cursor:pointer'>xxxxxxxx</span></div></div>", Click("""{"role":"option"}"""), "*", ""),
        new("a date to be read only", "<label>Day <input type=date readonly value=2026-01-01 onchange=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Day"},"value":"2027-03-14"}"""), "* not_editable", ""),
        new("a choice that is taken back", "<label>Land <select onchange=\"this.value='fr'\"><option value=fr>France<option value=gh>Ghana</select></label>", Fill("""{"on":{"name":"Land"},"value":"Ghana"}"""), "suspected_noop no_change"),
        new("a choice that is taken back a little later", "<label>Land <select onchange=\"setTimeout(()=>this.value='fr',60)\"><option value=fr>France<option value=gh>Ghana</select></label>", Fill("""{"on":{"name":"Land"},"value":"Ghana"}"""), "suspected_noop no_change"),
        new("a date that is taken back", "<label>Day <input type=date onchange=\"setTimeout(()=>this.value='',20)\"></label>", Fill("""{"on":{"name":"Day"},"value":"2027-03-14"}"""), "suspected_noop no_change"),
        new("the second choice undoes the first", "<label>A <select id=a><option>x<option>y</select></label><label>B <select onchange=\"a.value='x'\"><option>1<option>2</select></label>", Fill("""{"on":{"name":"A"},"value":"y"},{"on":{"name":"B"},"value":"2"}"""), "partial no_change", null, "\"got\":\"x\""),
        new("the second field clears a box", "<label><input type=checkbox id=a> Terms</label><label>B <input oninput=\"a.checked=false\"></label>", Fill("""{"on":{"name":"Terms"},"checked":true},{"on":{"name":"B"},"value":"2"}"""), "partial no_change"),
        new("something came, beside a page that adds to its body", "<button onclick=\"L('sent');this.after('Sent')\">Send</button><script>setInterval(()=>document.body.append(document.createElement('i')),300)</script>", Click("""{"name":"Send"}"""), "confirmed", "sent", null, null, 1300),
        new("a button that starts a clock", "<button onclick=\"L('s');setInterval(()=>c.textContent=+c.textContent+1,300)\">Start</button><p id=c>0</p>", Click("""{"name":"Start"}"""), "confirmed", "s", Wait: 2700),
        new("one question, and the answer tells it", "<button onclick=\"confirm('Sure?')\">Del</button>", Click("""{"name":"Del"}"""), "confirmed", null, "Sure?"),
        new("typed after a mail address", "<label>Mail <input type=email value=ada oninput=\"L(this.value)\"></label>", """{"step":"type","on":{"name":"Mail"},"text":"@x.org"}""", "confirmed", "*,ada@x.org"),
        new("a dialog while typing", "<label>Q <input oninput=\"if(this.value.length==2)alert('Hi')\"></label><button onclick=\"L(document.querySelector('input').value)\">n</button>", Fill("""{"on":{"name":"Q"},"value":"abcdef"}""") + "," + Click("""{"name":"n"}"""), "partial dialog_open|not_run"),
        new("a dialog when the button goes down", "<button onmousedown=\"L('down');alert('Hi')\" >Go</button><script>addEventListener('mouseup',()=>L('up'),true);addEventListener('mousemove',e=>L('buttons'+e.buttons))</script><button onclick=\"L('two')\">Two</button>", Click("""{"name":"Go"}""") + "," + Click("""{"name":"Two"}"""), "confirmed|*"),
        new("a dialog when a key goes down", "<input aria-label=Q onkeydown=\"L('down');if(!window.z){z=1;alert('Hi')}\" onkeyup=\"L('up')\">", """{"step":"type","on":{"name":"Q"},"keys":"a"}""", "*", "down,up"),
        new("one question after another", "<button onclick=\"for(let i=0;i<8;i++)L(confirm('Q'+i))\">Del</button>", Click("""{"name":"Del"}""") + string.Concat(Enumerable.Repeat(""",{"step":"answerDialog","accept":true}""", 8)), "confirmed|confirmed|confirmed|confirmed|confirmed|confirmed|confirmed|confirmed|confirmed"),
        new("many alerts", "<button onclick=\"for(let i=0;i<5;i++)alert('Q'+i);L('end')\">Del</button>", Click("""{"name":"Del"}"""), "confirmed", "end"),
        new("leaving with work that is not saved", "<label>A <input></label><script>onbeforeunload=e=>{e.preventDefault();e.returnValue='x'}</script>", Fill("""{"on":{"name":"A"},"value":"1"}""") + """,{"step":"navigate","to":"about:blank"},{"step":"answerDialog","accept":true}""", "confirmed|*|*"),
        new("closing with work that is not saved", "<label>A <input></label><script>onbeforeunload=e=>{e.preventDefault();e.returnValue='x'}</script>", Fill("""{"on":{"name":"A"},"value":"1"}""") + """,{"step":"closeTab"}""", "confirmed|*"),
        new("a page that never comes back", "<button onclick=\"for(;;);\">Go</button>", Click("""{"name":"Go"}""") + "," + Click("""{"name":"Go"}"""), "*|not_run"),
        new("a question that has an answer already", "<button onclick=\"L(prompt('Name','Ada'))\">P</button>", Click("""{"name":"P"}""") + """,{"step":"answerDialog","accept":true}""", "confirmed|confirmed", "Ada"),
        new("a tab that closes itself goes back to who opened it", "<button onclick=\"L('right')\">Delete</button><button onclick=\"window.open('about:blank').document.write('<button onclick=window.close()>Done</button>')\">Open</button>", """{"step":"navigate","tab":"new","to":"data:text/html,<title>Else</title><button onclick=this.after(1)>Delete</button>"},{"step":"click","tab":"t1","on":{"name":"Open"}},{"step":"click","on":{"name":"Done"}},{"step":"click","on":{"name":"Delete"}}""", "confirmed|confirmed|*|*", "right"),
        new("raw with one name twice", "<p>x</p>", """{"step":"send","method":"Page.navigate","params":{"url":"about:blank","url":"about:blank"}}""", "refused invalid_step"),
        new("a dead button among many clocks, after a question", "<button onclick=\"L(confirm('Sure?'))\">Del</button><button>Dead</button><script>for(let i=0;i<8;i++){const p=document.createElement('p');p.textContent=0;document.body.append(p);setInterval(()=>p.textContent=+p.textContent+1,500)}</script>", Click("""{"name":"Del"}""") + "," + """{"step":"answerDialog","accept":true}¦""" + Click("""{"name":"Dead"}"""), "confirmed|confirmed|suspected_noop"),
        new("a dead button among many clocks, and no question", "<button onclick=\"L(1)\">Del</button><button>Dead</button><script>for(let i=0;i<8;i++){const p=document.createElement('p');p.textContent=0;document.body.append(p);setInterval(()=>p.textContent=+p.textContent+1,500)}</script>", Click("""{"name":"Del"}""") + "¦" + Click("""{"name":"Dead"}"""), "*|suspected_noop"),
        new("a tab that is gone at once", "<button onclick=\"window.open('about:blank').close()\">Open</button><button>Dead</button>", Click("""{"name":"Open"}""") + "," + Click("""{"name":"Dead"}"""), "confirmed|suspected_noop", null, "was closed by its page again"),
        new("a tab that is gone before the answer", "<button onclick=\"const w=window.open('about:blank');w.document.write('<p>Wait</p>');setTimeout(()=>w.close(),250)\">Open</button>", Click("""{"name":"Open"}""") + """¦{"step":"wait","tab":"t1","on":{"text":"Open"}}""", "confirmed|confirmed", null, "was closed by its page"),
        new("a tab that closes itself between two calls", "<button onclick=\"L('right')\">Delete</button><button onclick=\"const w=window.open('about:blank');w.document.write('<p>Wait</p>');setTimeout(()=>w.close(),1800)\">Open</button>", """{"step":"navigate","tab":"new","to":"data:text/html,<title>Else</title><button onclick=this.after(1)>Delete</button>"},{"step":"click","tab":"t1","on":{"name":"Open"}}¦{"step":"click","on":{"name":"Delete"}}""", "confirmed|confirmed|*", "right", "tab_closed"),
        new("it says it is done", "<button onclick=\"L('ordered');alert('Order placed')\">Order</button>", Click("""{"name":"Order"}"""), "confirmed", "ordered"),
        new("two questions, answered in two calls", "<button onclick=\"L(confirm('Save?'));L(confirm('Delete all?'))\">Go</button>", Click("""{"name":"Go"}""") + """¦{"step":"answerDialog","accept":true}""", "confirmed|confirmed", "true,false", "Delete all?"),
        new("a big page that moves while it is looked at", "<div style='height:3000px'></div><div style='position:relative;height:60px'><button id=a style='position:absolute;left:0;width:100px;height:50px' onclick=\"L('keep')\">Keep</button><button id=b style='position:absolute;left:200px;width:100px;height:50px' onclick=\"L('DELETED')\">Delete</button></div><script>let h='';for(let i=0;i<20000;i++)h+='<p>Words of '+i+'</p>';document.body.insertAdjacentHTML('beforeend',h);addEventListener('scroll',()=>setTimeout(()=>{a.style.left='200px';b.style.left='0'},150),{once:true})</script>", Click("""{"name":"Keep"}"""), "*", "!DELETED"),
        new("a masked editor", "<div contenteditable role=textbox aria-label=Pin style='-webkit-text-security:disc'>12</div>", Click("""{"name":"Pin"}""") + "," + """{"step":"type","text":"34"}""", "*|*", null, null),
        new("a raw press at a ref", "<button style='margin:10.3px;width:61px;height:23px' onclick=\"L('yes')\">Go</button>", "RAWPRESS", "unverifiable|unverifiable", "yes"),
        new("a card with a cross that is a span", "<div role=button aria-label=Card onclick=\"L('card')\" style='width:200px;height:60px;cursor:pointer'><span onclick=\"event.stopPropagation();L('REMOVED')\" style='display:block;margin:0 50px;height:60px'>x</span></div>", Click("""{"name":"Card"}"""), "*", "card"),
        new("an editor where enter sends", "<div contenteditable role=textbox aria-label=Note onkeydown=\"if(event.key=='Enter'&&!event.shiftKey){event.preventDefault();L('SENT '+this.innerText)}\"></div>", """{"step":"type","on":{"name":"Note"},"text":"Dear\nyou"}""", "*", ""),
        new("hover opens a menu over it", "<style>nav ul{display:none;position:absolute;top:0;left:0;margin:0;padding:0;background:#fff}nav:hover ul{display:block}a{display:block;width:120px;height:30px}</style><nav style='position:relative'><a href='#all' onclick=\"L('all')\">Products</a><ul><a href='#sale' onclick=\"L('SIGN OUT')\">Sign out</a></ul></nav>", Click("""{"name":"Products"}"""), "refused element_covered", ""),
        new("the same box twice", "<ul><li><span>Ada</span> <input type=checkbox aria-label=Admin checked><li><span>Eve</span></ul>", Fill("""{"on":{"ref":"REF(Admin)"},"checked":true}"""), "refused stale_element", null, null, "document.querySelector('span').textContent='Mallory'"),
        // ------------------------------------------------ hover, drag, scroll, wait
        new("move: a menu that opens under the pointer", "<style>#m ul{display:none}#m:hover ul{display:block}</style><nav id=m><a href='#'>Products</a><ul><li><a href='#mugs'>Mugs</a></ul></nav>", """{"step":"hover","on":{"name":"Products"}}""", "confirmed", null, "Mugs"),
        new("move: a hover that does nothing, on a disabled one", "<button disabled>Go</button>", """{"step":"hover","on":{"name":"Go"}}""", "suspected_noop"),
        new("move: a card that the page moves itself", "<style>div{position:absolute;width:80px;height:40px;user-select:none}</style><div id=a style='left:10px;top:10px' role=button>Card</div><div id=b style='left:500px;top:300px' role=region aria-label=Done></div><script>a.onpointerdown=()=>{onpointermove=e=>{a.style.left=e.clientX-40+'px';a.style.top=e.clientY-20+'px'};onpointerup=e=>{onpointermove=null;L(document.elementsFromPoint(e.clientX,e.clientY).includes(b)?'done':'missed');b.textContent='Card is here'}}</script>", """{"step":"drag","on":{"name":"Card"},"to":{"role":"region","name":"Done"}}""", "confirmed", "done"),
        new("move: a card that the browser carries", "<div id=a draggable=true style='width:100px'>Card</div><div id=b role=region aria-label=Done style='margin-top:200px;height:80px'></div><script>a.ondragstart=e=>e.dataTransfer.setData('text/plain','c1');b.ondragover=e=>e.preventDefault();b.ondrop=e=>{e.preventDefault();L('dropped '+e.dataTransfer.getData('text/plain'));b.append(a)};a.ondragend=()=>L('end')</script>", """{"step":"drag","on":{"text":"Card"},"to":{"role":"region","name":"Done"}}""", "confirmed", "dropped c1,end"),
        new("move: onto something far below", "<div id=a draggable=true style='width:100px'>Card</div><div id=b role=region aria-label=Done style='margin-top:3000px;height:80px'></div><script>a.ondragstart=e=>e.dataTransfer.setData('text/plain','c1');b.ondragover=e=>e.preventDefault();b.ondrop=e=>{e.preventDefault();L('dropped');b.append(a)}</script>", """{"step":"drag","on":{"text":"Card"},"to":{"role":"region","name":"Done"}}""", "confirmed", "dropped"),
        new("move: with a key held", "<button id=a>Card</button><button id=b style='margin-left:300px'>There</button><script>onpointerup=e=>L('alt '+e.altKey)</script>", """{"step":"drag","on":{"name":"Card"},"to":{"name":"There"},"modifiers":["alt"]}""", "*", "alt true"),
        new("move: a drag that does nothing", "<button>Card</button><button style='margin-left:300px'>There</button>", """{"step":"drag","on":{"name":"Card"},"to":{"name":"There"}}""", "suspected_noop"),
        new("move: words from the first to the last", "<p>Hello. Dear Ada, this is a long text with</p><p>kind regards from Accra and more.</p><script>onmouseup=()=>setTimeout(()=>L(String(getSelection()).replace(/\\s+/g,' ')))</script>", """{"step":"drag","on":{"text":"Dear"},"to":{"text":"regards"}}""", "confirmed", null, "\"got\":\"Dear Ada, this is a long text with kind regards\""),
        new("move: into a frame", "<div id=a style='width:80px;height:30px' role=button>Card</div><iframe title=Inner style='margin:100px;width:300px;height:200px' srcdoc=\"<button style='margin:50px' id=t>Target</button><script>t.onpointerup=()=>parent.postMessage('in','*')</script>\"></iframe><script>onmessage=e=>L(e.data)</script>", """{"step":"drag","on":{"name":"Card"},"to":{"name":"Target"}}""", "*", "in"),
        new("move: a screen down and what comes into sight", "<h1>Top</h1><p style='height:1400px'></p><h2>Below</h2><p style='height:2000px'></p><script>onwheel=()=>log.push('wheel')</script>", """{"step":"scroll","down":1}""", "confirmed", "wheel"),
        new("move: to the end, and no further", "<h1>Top</h1><p style='height:1400px'></p><h2>Below</h2>", """{"step":"scroll","down":5},{"step":"scroll","down":1}""", "confirmed|confirmed", null, "\"end\":true"),
        new("move: an application that scrolls a box", "<style>html,body{height:100%;margin:0;overflow:hidden}</style><nav style='height:60px'>Menu</nav><main id=m style='height:600px;overflow:auto'><p style='height:3000px'>Long</p></main><script>m.onscroll=()=>{if(log.length<1)L(m.scrollTop>100?'scrolled':'little')}</script>", """{"step":"scroll","down":1}""", "confirmed"),
        new("move: a box within the page", "<ul id=u aria-label=Log tabindex=0 style='height:100px;overflow:auto'>LINES</ul><p style='height:3000px'></p><button style='position:fixed;bottom:0' onclick=\"L(u.scrollTop>50&&scrollY==0)\">Say</button>", """{"step":"scroll","on":{"role":"list","name":"Log"},"down":1},""" + Click("""{"name":"Say"}"""), "confirmed|*", "true"),
        new("move: the page, with a box under the pointer", "<div style='height:700px;overflow:auto'><p style='height:900px'>In</p></div><p style='height:3000px'></p><button style='position:fixed;top:0' onclick='L(scrollY)'>Say</button>", """{"step":"scroll","down":1},""" + Click("""{"name":"Say"}"""), "confirmed|*", "720"),
        new("move: a wheel that the page takes", "<div id=map role=application aria-label=Map style='width:400px;height:300px;background:#cde'><span id=z>Zoom 1</span></div><script>map.addEventListener('wheel',e=>{e.preventDefault();z.textContent='Zoom 2';L(e.deltaY<0?'in':'out')},{passive:false})</script>", """{"step":"scroll","on":{"role":"application","name":"Map"},"down":-1}""", "confirmed", "in"),
        new("move: to something", "<p style='height:3000px'></p><h2 id=h>Prices</h2><p style='height:2000px'></p><button style='position:fixed;top:0' onclick='const r=h.getBoundingClientRect();L(r.top>0&&r.bottom<innerHeight)'>Say</button>", """{"step":"scroll","to":{"name":"Prices"}},""" + Click("""{"name":"Say"}"""), "confirmed|*", "true"),
        new("move: a page that loads more as it is scrolled", "<div id=l><p style='height:1200px'>One</p></div><script>onscroll=()=>{if(scrollY+innerHeight>document.body.scrollHeight-200&&!window.n){n=1;setTimeout(()=>l.insertAdjacentHTML('beforeend','<h2>More came</h2><p style=height:900px>x</p>'),200)}}</script>", """{"step":"scroll","down":1}""", "confirmed", null, "More came"),
        new("wait: for something that comes", "<script>setTimeout(()=>document.body.insertAdjacentHTML('beforeend','<h2>Welcome</h2>'),900)</script><p>x</p>", """{"step":"wait","on":{"text":"Welcome"}}""", "confirmed", null, "Welcome"),
        new("wait: until a box is no longer disabled", "<button id=b disabled onclick=\"L('go')\">Go</button><script>setTimeout(()=>b.disabled=false,900)</script>", """{"step":"wait","on":{"name":"Go","state":"disabled"},"gone":true},""" + Click("""{"name":"Go"}"""), "confirmed|*", "go"),
        new("wait: for what never comes", "<p>x</p>", """{"step":"wait","on":{"text":"Welcome"},"timeoutMs":600},""" + Click("""{"text":"x"}"""), "refused wait_timeout|not_run"),
        new("wait: for an address", "<script>setTimeout(()=>location.hash='orders',700)</script><p>x</p>", """{"step":"wait","address":"#orders"}""", "*"),
        new("wait: until the page has changed", "<p id=p>Wait</p><script>setTimeout(()=>p.textContent='Ready now',1500)</script>", """{"step":"wait"}""", "confirmed", null, "Ready now"),
        new("wait: several are there as well as one", "<p>Row</p><p>Row</p>", """{"step":"wait","on":{"text":"Row"}}""", "confirmed"),

        new("script: a value", "<p id=p>x</p><script>window.shop={mugs:3}</script>", """{"step":"script","code":"shop.mugs + 1"}""", "unverifiable", null, "\"got\":4"),
        new("script: await and return at the top", "<p>x</p>", """{"step":"script","code":"const a = await Promise.resolve([1, {b: 2}]);\nreturn a;"}""", "unverifiable", null, "\"got\":[1,{\"b\":2}]"),
        new("script: a thing of the page", "<button id=q data-n=7>Go</button>", """{"step":"script","on":{"name":"Go"},"code":"it.dataset.n"}""", "unverifiable", null, "\"got\":\"7\""),
        new("script: one that fails", "<p>x</p>", """{"step":"script","code":"nothing.at.all"}""", "unverifiable script_failed", null, "nothing is not defined"),
        new("script: one that is never done", "<p>x</p>", """{"step":"script","code":"await new Promise(() => {})"}""", "unverifiable script_failed", null, "5 s"),
        new("script: one that asks", "<p>x</p>", """{"step":"script","code":"L('a'); alert('Hi'); L('b')"}""", "unverifiable", "a,b", "The page said"),
        new("script: in a frame", "<iframe title=Inner srcdoc=\"<title>In</title><p>y</p>\"></iframe>", """{"step":"script","on":{"role":"webarea"},"code":"document.title"}""", "unverifiable", null, "\"got\":\"In\""),
        new("script: what it changes is shown", "<p id=p>x</p>", """{"step":"script","code":"p.textContent = 'Ready'"}""", "unverifiable", null, "Ready"),
    ];

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task Steps(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        var (wrong, slow) = (new ConcurrentQueue<string>(), new ConcurrentQueue<(long Ms, string Name)>());
        var open = new ConcurrentDictionary<string, byte>();
        var only = System.Environment.GetEnvironmentVariable("HPD_TEST_ONLY");
        await Parallel.ForEachAsync(Cases.Where(c => (only is null || c.Name.Contains(only)) && !Alone.Contains(c.Name)), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (c, stop) => await NamedAsync(c, stop));
        foreach (var name_ in Alone) if (only is null || name_.Contains(only)) await NamedAsync(Cases.Single(c => c.Name == name_), default);
        output.WriteLine("the slowest: " + string.Join(", ", slow.OrderByDescending(static s => s.Ms).Take(8).Select(static s => $"{s.Name} {s.Ms}")) + $"; all but the slowest ten take {slow.OrderBy(static s => s.Ms).Take(slow.Count - 10).Select(static s => s.Ms).DefaultIfEmpty().Average():0} ms");
        string.Concat(wrong).Should().BeEmpty();

        // A browser that is gone says nothing of why: then it is one of those that were open.
        async Task NamedAsync(Case c, CancellationToken stop)
        {
            open[c.Name] = 0;
            try { await OneAsync(c, stop); }
            catch (BrowserException e) when (e.Refusal == Refusal.BrowserLost) { throw new InvalidOperationException($"The browser ended while these were open: {string.Join(" | ", open.Keys)}", e); }
            open.TryRemove(c.Name, out byte gone);
        }

        async Task OneAsync(Case c, CancellationToken stop)
        {
            if (c.Name.StartsWith("as on a phone") && hub.Client.Protocol == BrowserProtocol.Bidi) return;       // it says that it cannot
            await using var conversation = await hub.OpenConversationAsync(stop);
            var address = PageTests.Address("<!doctype html><meta charset=utf-8><title>.</title>" + Log + c.Html.Replace("PAD", new string('w', 400)).Replace("LINES", string.Concat(Enumerable.Range(1, 40).Select(static n => $"<li>Line {n}"))));
            var tab = conversation.Current = await conversation.OpenTabAsync(address, stop);
            var reader = new PageReader(hub, conversation, tab);
            var view = await PageTests.UntilAsync(reader, static v => !v.Loading && v.Title == ".");
            await reader.ToldAsync(view.Text, stop);
            if (c.Then is { } then) await ValueAsync(hub, conversation, tab, then);
            await Task.Delay(c.Wait == 0 && c.Name.Contains("clock") ? 1300 : c.Wait, stop);
            var steps = c.Steps.Replace("LONG", string.Concat(Enumerable.Repeat("word. ", 500))).Replace("ADDRESS", address).Replace("RAWPRESS", hub.Client.Protocol == BrowserProtocol.Cdp
                ? """{"step":"send","method":"Input.dispatchMouseEvent","params":{"type":"mousePressed","x":"$b1.x","y":"$b1.y","button":"left","clickCount":1}},{"step":"send","method":"Input.dispatchMouseEvent","params":{"type":"mouseReleased","x":"$b1.x","y":"$b1.y","button":"left","clickCount":1}}"""
                : """{"step":"send","method":"input.performActions","params":{"context":"t1","actions":[{"type":"pointer","id":"m","actions":[{"type":"pointerMove","x":"$b1.x","y":"$b1.y"},{"type":"pointerDown","button":0},{"type":"pointerUp","button":0}]}]}},{"step":"send","method":"input.releaseActions","params":{"context":"t1"}}""");
            steps = System.Text.RegularExpressions.Regex.Replace(steps, @"REF\((.*?)\)", m => System.Text.RegularExpressions.Regex.Matches(view.Lines.First(l => l.Contains(m.Groups[1].Value)), @"\bb\d+\b")[^1].Value);
            var clock = Stopwatch.StartNew();
            var (said, effects) = ("", "");
            try
            {
                foreach (var call in steps.Split('¦'))
                {
                    if (said.Length > 0) await Task.Delay(2500, stop);
                    var result = await new BrowserActor(conversation, c.Name.StartsWith("script:") ? new() { Allowed = static _ => true } : new()).RunAsync(ContractTests.Steps(call), stop);
                    said += JsonSerializer.Serialize(result, new JsonSerializerOptions(BrowserJson.Default.Options) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                    effects += (effects.Length > 0 ? "|" : "") + string.Join('|', result.Steps.Select(static s => s.Effect + (s.Error is { } e ? " " + e.Code : "")));
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { (said, effects) = (e.ToString(), "threw"); }
            slow.Enqueue((clock.ElapsedMilliseconds, c.Name));

            var log = "?";
            try
            {
                // One after the other, as long as more come.
                for (var i = 0; i < 10 && conversation.Tabs.FirstOrDefault(static t => t.Dialog.IsCompletedSuccessfully) is { } asking; i++, await Task.Delay(200, stop)) await new PageActor(hub, conversation, asking).AnswerAsync(false, null, stop);
                log = await ValueAsync(hub, conversation, tab, "log.join()").WaitAsync(TimeSpan.FromSeconds(8), stop);
            }
            catch (Exception e) when (e is BrowserException or TimeoutException or KeyNotFoundException) { log = e.Message; }
            var fits = c.Effects.Split('|').Zip(effects.Split('|')).All(static p => p.First == p.Second || p.First == "*" || p.First.StartsWith("* ") && p.Second.EndsWith(p.First[1..])) && c.Effects.Count(static x => x == '|') == effects.Count(static x => x == '|');
            if (!fits || c.Says is { } words && !said.Contains(words) || c.Log is { } seen && !(seen.StartsWith('*') ? log.EndsWith(seen[1..]) : seen.StartsWith('!') ? !log.Contains(seen[1..]) : log == seen))
                wrong.Enqueue($"\n== {c.Name}: {effects}, log [{log}]\n   wanted {c.Effects}, log [{c.Log}] {c.Says}\n   {said}");
        }
    }

    /// <summary>A page uses its rows again, goes elsewhere, and is told raw commands.</summary>
    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task What_was_shown_and_where_it_goes(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        async Task<BrowserActResult> ActAsync(string steps)
        {
            var result = await new BrowserActor(conversation, new()).RunAsync(ContractTests.Steps(steps), default);
            output.WriteLine($"{steps}\n  {JsonSerializer.Serialize(result, BrowserJson.Default.BrowserActResult)}");
            return result;
        }
        string To(string html) => $$"""{"step":"navigate","to":"{{PageTests.Address(html)}}"}""";

        // The first page makes the tab.
        (await ActAsync(To("<title>People</title><script>var log=[]</script><ul>" + string.Concat(new[] { "Ada Lovelace, London", "Bob Smith, Accra", "Eve Jones, Lome" }.Select(static p => $"<li><span>{p}</span> <button onclick=\"log.push(this.previousElementSibling.textContent)\">Delete</button>")) + "</ul>")))
            .Should().Match<BrowserActResult>(static r => r.Ok && r.Page!.Title == "People" && r.Page.Tab == "t1");
        var reader = new PageReader(hub, conversation, conversation.Current!);
        var shown = (await reader.ReadAsync()).Text;
        await reader.ToldAsync(shown, default);
        var ada = System.Text.RegularExpressions.Regex.Match(shown, @"Ada.*?\b(b\d+)\b").Groups[1].Value;

        // Ada is gone, and the page shows Bob in her row, with the same button.
        await ValueAsync(hub, conversation, conversation.Current!, "(()=>{const s=[...document.querySelectorAll('li span')];for(let i=0;i<2;i++)s[i].textContent=s[i+1].textContent;s[2].parentElement.remove()})()");
        var refused = await ActAsync(Click($$"""{"ref":"{{ada}}","role":"button","name":"Delete"}"""));
        refused.Steps[0].Error!.Code.Should().Be("stale_element");
        refused.Steps[0].Error!.Message.Should().Contain("Bob Smith");
        (await ValueAsync(hub, conversation, conversation.Current!, "log.join()")).Should().BeEmpty("nobody asked for Bob to be deleted");
        // It has been told now, so the same again is meant.
        (await ActAsync(Click($$"""{"ref":"{{ada}}"}"""))).Steps[0].Effect.Should().NotBe(Effects.Refused);
        (await ValueAsync(hub, conversation, conversation.Current!, "log.join()")).Should().Be("Bob Smith, Accra");
        refused.View.Should().Contain("Bob Smith", "what is there now is shown with the refusal");

        // Elsewhere the ref is nobody's.
        (await ActAsync(To("<title>Second</title><button>Delete</button>") + "," + Click($$"""{"ref":"{{ada}}"}"""))).Steps.Select(static s => s.Error?.Code).Should().Equal(null, "stale_element");
        (await ActAsync("""{"step":"navigate","to":"back"}""")).Page!.Title.Should().Be("People");
        (await ActAsync("""{"step":"navigate","to":"back"},{"step":"navigate","to":"back"}""")).Steps[1].Should().Match<StepAnswer>(static s => s.Effect == Effects.Refused || s.Effect == Effects.NotRun);
        (await ActAsync("""{"step":"navigate","to":"forward"},{"step":"navigate","to":"reload"}""")).Ok.Should().BeTrue();
        var nowhere = await ActAsync("""{"step":"navigate","to":"https://shop.example/a?key=1"},{"step":"click","on":{"name":"x"}}""");
        nowhere.Steps.Select(static s => s.Effect).Should().Equal(Effects.SuspectedNoop, Effects.NotRun);
        nowhere.Steps[0].Error!.Code.Should().Be("navigation_failed");
        nowhere.Steps[0].Error!.Message.Should().StartWith("https://shop.example/a did not open: ").And.NotContain("key");

        // Another tab, named, and closed.
        (await ActAsync($$$"""{"step":"navigate","tab":"new","to":"{{{PageTests.Address("<title>Two</title><p>x</p>")}}}","size":{"width":500,"height":400}}""")).Should().Match<BrowserActResult>(static r => r.Page!.Tab == "t2" && r.Tabs!.Single().Tab == "t1");
        (await ValueAsync(hub, conversation, conversation.Current!, "innerWidth")).Should().Be("500");
        (await ActAsync("""{"step":"closeTab"}""")).Page!.Tab.Should().Be("t1");

        // Raw commands: checked, kept to the tab, and told as they are.
        var cdp = hub.Client.Protocol == BrowserProtocol.Cdp;
        var right = await ActAsync(cdp ? """{"step":"send","method":"Emulation.setTimezoneOverride","params":{"timezoneId":"Africa/Accra"}}""" : """{"step":"send","method":"emulation.setTimezoneOverride","params":{"timezone":"Africa/Accra"}}""");
        right.Steps[0].Effect.Should().Be(Effects.Unverifiable);
        right.Ok.Should().BeTrue();
        (await ActAsync(cdp ? """{"step":"send","method":"Emulation.setTimezoneOverride","params":{"timezone":"x"}}""" : """{"step":"send","method":"emulation.setTimezoneOverride","params":{"timezoneId":"x"}}""")).Steps[0].Error!.Code.Should().Be("unknown_parameter");
        (await ActAsync(cdp ? """{"step":"send","method":"emulation.setTimezoneOverride"}""" : """{"step":"send","method":"Emulation.setTimezoneOverride"}""")).Steps[0].Error!.Code.Should().Be("wrong_protocol");
        (await ActAsync(cdp ? """{"step":"send","method":"Runtime.evaluate","params":{"expression":"1"}}""" : """{"step":"send","method":"script.evaluate","params":{"expression":"1","target":{"context":"t1"},"awaitPromise":false}}""")).Steps[0].Effect.Should().Be(Effects.Refused);
    }

    /// <summary>
    /// Steps on real sites, for a person to look at: HPD_TEST_ACTS is a file with lines of "allow" and a host, of "#" and a name, and under it lists of steps, one call each.
    /// </summary>
    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("firefox")]
    public async Task Real_sites(string name)
    {
        var acts = System.Environment.GetEnvironmentVariable("HPD_TEST_ACTS");
        Skip.If(acts is null, "HPD_TEST_ACTS is not set");
        var lines = await File.ReadAllLinesAsync(acts);
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Only([.. lines.Where(static l => l.StartsWith("allow ", StringComparison.Ordinal)).Select(static l => l[6..])]));
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        var tasks = string.Join('\n', lines.Where(static l => !l.StartsWith("allow ", StringComparison.Ordinal))).Split("\n# ", StringSplitOptions.RemoveEmptyEntries);
        await Parallel.ForEachAsync(tasks, new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (task, stop) =>
        {
            await using var conversation = await hub.OpenConversationAsync(stop);
            var said = new System.Text.StringBuilder();
            var asked = new ConcurrentQueue<string>();
            foreach (var call in task.Split('\n')[1..].Where(static l => l.Length > 0))
            {
                var clock = Stopwatch.StartNew();
                try
                {
                    var result = await new BrowserActor(conversation, new()
                    {
                        Ask = (sending, _) =>
                        {
                            asked.Enqueue($"{sending.Step} {sending.On?.Name}: {sending.Method} {sending.Address} {sending.Operation} ({sending.FieldCount})");
                            return Task.FromResult(new SendingAnswer(true));
                        },
                    }).RunAsync(ContractTests.Steps(call), stop);
                    said.Append($"\n> {call}\n  {clock.ElapsedMilliseconds} ms {string.Join(" | ", result.Steps.Select(static s => $"{s.Step} {s.Effect} {s.Got?.GetRawText()} {(s.Error is { } e ? $"{e.Code}: {e.Message} {string.Join(", ", e.Things?.Select(static t => $"{t.Role} {t.Name ?? t.Text}") ?? [])}" : "")}"))}\n  {result.Page?.Title} {result.Page?.Address} {string.Join("; ", result.Notes?.Select(static n => $"{n.Kind} {n.Text}") ?? [])}\n{result.View?.Replace("\n", "\n      ").Insert(0, "      ")}");
                }
                catch (Exception e) when (e is not OperationCanceledException) { said.Append($"\n> {call}\n  {clock.ElapsedMilliseconds} ms THREW {e}"); }
            }
            output.WriteLine($"\n== {task.Split('\n')[0].TrimStart('#', ' ')}{string.Concat(asked.Select(static a => $"\n  ASKED {a}"))}{said}");
        });
    }

    private sealed class Clock : TimeProvider
    {
        public long Minutes { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Minutes * 60;
    }

    [Fact]
    public async Task A_call_that_is_run_again_does_nothing_again()
    {
        var (time, done) = (new Clock(), 0);
        var store = new ReplyStore(time);
        Task<BrowserActResult> Act() { done++; return Task.FromResult(new BrowserActResult { Ok = true, Steps = [new() { Step = "click", Effect = Effects.Confirmed }] }); }
        (await store.OnceAsync("a", 1, Act)).Notes.Should().BeNull();
        var again = await store.OnceAsync("a", 1, Act);
        (done, again.Ok, again.Notes!.Single().Kind).Should().Be((1, true, NoteKinds.Repeated));
        time.Minutes = 11;
        (await store.OnceAsync("a", 1, Act)).Error!.Code.Should().Be("replay_unknown");
        await FluentActions.Awaiting(() => store.OnceAsync("b", 1, static () => throw new IOException())).Should().ThrowAsync<IOException>();
        (await store.OnceAsync("b", 1, Act)).Error!.Code.Should().Be("replay_unknown", "it broke off, and nobody knows what it had done");
        done.Should().Be(1);
    }

    /// <summary>What an expression gives in the page's own world.</summary>
    internal static async Task<string> ValueAsync(BrowserHub hub, BrowserConversation conversation, BrowserTab tab, string expression)
    {
        var cdp = hub.Client.Protocol == BrowserProtocol.Cdp;
        var answer = await hub.Client.SendAsync(cdp ? "Runtime.evaluate" : "script.evaluate", System.Text.Encoding.UTF8.GetBytes(cdp
            ? JsonSerializer.Serialize(new { expression, returnByValue = true }) : JsonSerializer.Serialize(new { expression, target = new { context = tab.Id }, awaitPromise = false })), cdp ? tab.Session : null);
        return answer.GetProperty("result").TryGetProperty("value", out var value) ? value.ToString() : answer.GetRawText();
    }
}
