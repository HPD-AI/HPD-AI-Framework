import json, sys
d = json.load(open(sys.argv[1]))
NS = {'unshare', 'setns', 'clone', 'clone3'}
out = []
for s in d['syscalls']:
    names = set(s['names'])
    caps = (s.get('includes') or {}).get('caps')
    excaps = (s.get('excludes') or {}).get('caps')
    arches = (s.get('includes') or {}).get('arches') or (s.get('excludes') or {}).get('arches')
    # non-s390 clone masked rule (exclude CAP_SYS_ADMIN) and clone3 ENOSYS rule are replaced by the allow below
    if names & NS and excaps == ['CAP_SYS_ADMIN'] and not (s.get('includes') or {}).get('arches'):
        if s['names'] in (['clone'], ['clone3']):
            continue
    out.append(s)
out.append({"names": sorted(NS), "action": "SCMP_ACT_ALLOW",
            "comment": "hpd browser-sandbox: namespace creation a browser's own sandbox uses, without CAP_SYS_ADMIN"})
d['syscalls'] = out
json.dump(d, open(sys.argv[2], 'w'), indent=1)
