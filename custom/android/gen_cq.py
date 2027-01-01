import re, os, json, sys

def strip_comments(s):
    return re.sub(r'/\*.*?\*/', '', s, flags=re.S)

def find_matching(s, open_idx, open_ch='{', close_ch='}'):
    depth = 0; i = open_idx
    while i < len(s):
        c = s[i]
        if c in '"\'':
            q = c; i += 1
            while i < len(s):
                if s[i] == '\\': i += 2; continue
                if s[i] == q: break
                i += 1
        elif c == '/' and s[i:i+2] == '/*':
            j = s.find('*/', i+2); i = (j+1 if j >= 0 else len(s)); continue
        elif c == open_ch:
            depth += 1
        elif c == close_ch:
            depth -= 1
            if depth == 0: return i
        i += 1
    return -1

def split_top(s, sep=','):
    out=[]; start=0; depth=0; i=0
    while i < len(s):
        c=s[i]
        if c in '"\'':
            q=c; i+=1
            while i<len(s):
                if s[i]=='\\': i+=2; continue
                if s[i]==q: break
                i+=1
        elif c in '([': depth+=1
        elif c in ')]': depth-=1
        elif c==sep and depth==0:
            out.append(s[start:i]); start=i+1
        i+=1
    out.append(s[start:])
    return [x.strip() for x in out if x.strip()]

def split_word_top(s, word):
    # split on top-level " word "
    out=[]; start=0; depth=0; i=0; w=' '+word+' '
    while i < len(s):
        c=s[i]
        if c in '([': depth+=1
        elif c in ')]': depth-=1
        elif depth==0 and s[i:i+len(w)].lower()==w:
            out.append(s[start:i]); start=i+len(w); i=start; continue
        i+=1
    out.append(s[start:])
    return [x.strip() for x in out if x.strip()]

def value_js(v):
    v=v.strip()
    m=re.match(r'^calc\((.*)\)$', v, flags=re.I)
    if m:
        parts=[p.strip() for p in re.split(r'\s*\+\s*', m.group(1))]
        terms=[]
        for p in parts:
            mm=re.match(r'^([\d.]+)em$', p)
            if mm: terms.append(f'({mm.group(1)}*fs)'); continue
            mm=re.match(r'^([\d.]+)px$', p)
            if mm: terms.append(mm.group(1)); continue
            mm=re.match(r'^([\d.]+)$', p)
            if mm: terms.append(mm.group(1)); continue
            raise ValueError('bad calc term '+p)
        return '(' + '+'.join(terms) + ')'
    mm=re.match(r'^([\d.]+)px$', v)
    if mm: return mm.group(1)
    mm=re.match(r'^([\d.]+)$', v)
    if mm: return mm.group(1)
    raise ValueError('bad value '+v)

def cond_js(cond):
    cond=cond.strip()
    # drop optional container name: "gpu (max-height: 120px)"
    if not cond.startswith('('):
        cond=re.sub(r'^[A-Za-z_][\w-]*\s+', '', cond, count=1)
    ors=split_word_top(cond,'or')
    or_exprs=[]
    for o in ors:
        ands=split_word_top(o,'and')
        a_exprs=[]
        for t in ands:
            t=t.strip()
            if t.startswith('(') and t.endswith(')'): t=t[1:-1].strip()
            m=re.match(r'^(min-|max-)?(width|height)\s*:\s*(.+)$', t, flags=re.I)
            if m:
                kind, dim, val = m.group(1), m.group(2).lower(), m.group(3).strip()
                v=value_js(val); var='w' if dim=='width' else 'h'
                op='<=' if kind=='max-' else '>='
                a_exprs.append(f'({var}{op}{v})'); continue
            m=re.match(r'^(width|height)\s*(<=|>=|<|>)\s*(.+)$', t, flags=re.I)
            if m:
                dim, op, val = m.group(1).lower(), m.group(2), m.group(3).strip()
                var='w' if dim=='width' else 'h'
                a_exprs.append(f'({var}{op}{value_js(val)})'); continue
            m=re.match(r'^(min-|max-)?aspect-ratio\s*:\s*([\d.]+)\s*/\s*([\d.]+)$', t, flags=re.I)
            if m:
                kind=m.group(1); a=float(m.group(2)); b=float(m.group(3)); r=a/b if b else 0
                op='>=' if kind=='min-' else '<='
                a_exprs.append(f'((h>0?w/h:0){op}{r!r})'); continue
            raise ValueError('unknown condition term: '+t+' in '+cond)
        or_exprs.append('(' + '&&'.join(a_exprs) + ')')
    return '||'.join(or_exprs)

def first_compound(sel):
    # index where first combinator appears (space, >, +, ~) at depth 0, skipping strings
    depth=0; i=0
    while i < len(sel):
        c=sel[i]
        if c in '"\'':
            q=c; i+=1
            while i<len(sel):
                if sel[i]=='\\': i+=2; continue
                if sel[i]==q: break
                i+=1
        elif c in '([': depth+=1
        elif c in ')]': depth-=1
        elif depth==0 and (c in '>+~' or c.isspace()):
            return sel[:i].strip(), sel[i:].strip()
        i+=1
    return sel.strip(), ''

def transform_css(css, cond_ids, cond_exprs):
    out=[]; pos=0
    # iterate top-level @container only (verify depth 0)
    i=0; n=len(css); depth=0
    while i < n:
        c=css[i]
        if c in '"\'':
            q=c; i+=1
            while i<n:
                if css[i]=='\\': i+=2; continue
                if css[i]==q: break
                i+=1
            i+=1; continue
        if c=='/' and css[i:i+2]=='/*':
            j=css.find('*/',i+2); i=(j+2 if j>=0 else n); continue
        if depth==0 and css.startswith('@container', i) and (i+10>=n or not css[i+10].isalnum()):
            brace=css.find('{', i)
            prelude=css[i+len('@container'):brace].strip()
            end=find_matching(css, brace)
            body=css[brace+1:end]
            cid=cond_ids[prelude]
            # parse rules in body
            rules=[]; j=0
            while j < len(body):
                # skip ws/comments
                while j < len(body) and body[j].isspace(): j+=1
                if j>=len(body): break
                if body.startswith('/*',j):
                    k=body.find('*/',j+2); j=(k+2 if k>=0 else len(body)); continue
                ob=body.find('{', j)
                if ob<0: break
                sel=body[j:ob].strip()
                cb=find_matching(body, ob)
                decl=body[ob+1:cb].strip()
                j=cb+1
                sels=split_top(sel)
                gen=[]
                for s in sels:
                    s=re.sub(r'\s+',' ',s).strip()
                    first,rest=first_compound(s)
                    low=first.lower()
                    if not (low in ('html','body',':root','*')):
                        a=first+'[data-pb-cqx~="'+cid+'"]'+(' '+rest if rest else '')
                        gen.append('.pb-no-cq '+a)
                    b='[data-pb-cqx~="'+cid+'"] '+s
                    gen.append('.pb-no-cq '+b)
                if gen and decl:
                    rules.append(', '.join(gen)+' { '+decl+' }')
            out.append(css[pos:end+1])
            out.append('\n/* pb-cq polyfill for WebView < 105 */\n' + '\n'.join(rules) + '\n')
            pos=end+1; i=end+1; continue
        if c=='{': depth+=1
        elif c=='}': depth-=1
        i+=1
    out.append(css[pos:])
    return ''.join(out)

def collect_container_selectors(css):
    sels=set()
    # scan style rules at any nesting level (excluding @keyframes)
    for m in re.finditer(r'([^{}]+)\{([^{}]*)\}', css):
        sel=m.group(1).strip(); decl=m.group(2)
        if '@' in sel or sel.startswith('@'): continue
        if re.search(r'(^|[;\s])container-type\s*:', decl):
            # selector may include text after previous '}'? regex ensures no braces; may include comments stripped
            for s in split_top(sel):
                sels.add(re.sub(r'\s+',' ',s).strip())
    return sels

def main(www_dir):
    css_files=[]
    for root,ds,fs in os.walk(www_dir):
        for f in fs:
            if f.endswith('.css'): css_files.append(os.path.join(root,f))
    cond_ids={}; cond_exprs={}; all_sels=set()
    # collect conditions in file order
    parsed=[]
    for path in css_files:
        raw=open(path,encoding='utf-8').read()
        css=raw  # preserve as-is; comments handled by scanner
        # find @container preludes at depth 0
        i=0; n=len(css); depth=0; blocks=[]
        while i<n:
            c=css[i]
            if c in '"\'':
                q=c; i+=1
                while i<n:
                    if css[i]=='\\': i+=2; continue
                    if css[i]==q: break
                    i+=1
                i+=1; continue
            if c=='/' and css[i:i+2]=='/*':
                j=css.find('*/',i+2); i=(j+2 if j>=0 else n); continue
            if depth==0 and css.startswith('@container',i) and (i+10>=n or not css[i+10].isalnum()):
                brace=css.find('{',i); prelude=css[i+len('@container'):brace].strip(); end=find_matching(css,brace)
                blocks.append((prelude,end))
                if prelude not in cond_ids:
                    cid='c%d'%len(cond_ids); cond_ids[prelude]=cid; cond_exprs[cid]=cond_js(prelude)
                i=end+1; continue
            if c=='{': depth+=1
            elif c=='}': depth-=1
            i+=1
        all_sels |= collect_container_selectors(css)
        parsed.append((path,blocks))
    for path,blocks in parsed:
        if not blocks: continue
        raw=open(path,encoding='utf-8').read()
        new=transform_css(raw,cond_ids,cond_exprs)
        open(path,'w',encoding='utf-8',newline='').write(new)
    print('conditions',len(cond_ids))
    for k,v in cond_ids.items(): print(v,'<=',k,'=>',cond_exprs[v])
    print('container selectors',len(all_sels))
    for s in sorted(all_sels): print(' ',s)
    tpl_path=os.path.join(os.path.dirname(os.path.abspath(__file__)),'pb-cq-template.js')
    tpl=open(tpl_path,encoding='utf-8').read()
    js=tpl.replace('__COND_SRC__', json.dumps(cond_exprs, ensure_ascii=False))
    open(os.path.join(www_dir,'pb-cq.js'),'w',encoding='utf-8').write(js)
    print('wrote pb-cq.js', len(js))

if __name__=='__main__':
    main(sys.argv[1])

