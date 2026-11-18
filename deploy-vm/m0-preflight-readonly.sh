#!/usr/bin/env bash
# AWID Deploy VM - M0 live preflight. STRICTLY READ-ONLY.
#
# Run ON the Deploy VM (awid-deploy-vm) from a checkout of this repository, BEFORE installing the updated firewall policy:
#
#     bash deploy-vm/m0-preflight-readonly.sh [RULES_DIR] | tee preflight.txt        # RULES_DIR defaults to ./firewall
#
# It changes nothing: it never applies or reloads firewall rules (iptables-restore is only ever run with --test), never
# starts/stops/restarts/enables any service, never loads a kernel module (modprobe only with -n, a dry run), never installs
# a package, never clears conntrack, never creates, deletes or modifies a file, container, network or volume, and never
# prints environment variables, secrets, or the external client addresses seen in conntrack. Everything goes to stdout;
# redirect it on YOUR side if you want a record. Awid.Tests.Deploy.PreflightScriptTests scans this file for mutating
# commands and fails if it finds one.
#
# Refuses to run unless the hostname equals AWID_EXPECT_HOST (default "awid-deploy-vm"), so it cannot be run on the
# Tunnel VM by mistake.
#
# Status words: PASS (checked, consistent with the design), FAIL (checked, a problem), BLOCKED (could not be checked
# safely - e.g. no root), NOT VERIFIED (the check cannot be completed by reading state alone). Needs root for most checks:
# run as a user with passwordless sudo (the script uses "sudo -n" and never prompts).
set -u
export LC_ALL=C

EXPECT_HOST="${AWID_EXPECT_HOST:-awid-deploy-vm}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]:-$0}")" && pwd)"
RULES_DIR="${1:-${SCRIPT_DIR}/firewall}"
V4="${RULES_DIR}/docker-user.v4.rules"
V6="${RULES_DIR}/docker-user.v6.rules"

declare -a SUMMARY=()
emit() { printf '\n[%s] %s - %s\n' "$1" "$2" "$3"; SUMMARY+=("$1|$2|$3"); }
say() { printf '    %s\n' "$*"; }
show() { sed 's/^/      /'; }
cmd() { printf '    $ %s\n' "$*"; "$@" 2>&1 | show; }

# ---- guard: right machine -------------------------------------------------------------------------------------------
HOST="$(hostname -s 2>/dev/null || hostname 2>/dev/null)"
printf 'AWID Deploy VM - M0 live preflight (READ-ONLY)\n'
printf 'host=%s  expected=%s  date=%s\n' "${HOST}" "${EXPECT_HOST}" "$(date -u +%Y-%m-%dT%H:%M:%SZ)"
if [ "${HOST}" != "${EXPECT_HOST}" ]; then
  emit BLOCKED "00" "hostname '${HOST}' is not '${EXPECT_HOST}': refusing to run (set AWID_EXPECT_HOST only if the Deploy VM has another hostname)"
  exit 2
fi

# ---- privilege ------------------------------------------------------------------------------------------------------
SUDO=""
ROOT=no
if [ "$(id -u)" -eq 0 ]; then
  ROOT=yes
elif command -v sudo >/dev/null 2>&1 && sudo -n true >/dev/null 2>&1; then
  SUDO="sudo -n"
  ROOT=yes
fi
priv() { if [ -n "${SUDO}" ]; then ${SUDO} "$@"; else "$@"; fi; }

DK_PRIV=no
if command -v docker >/dev/null 2>&1 && ! docker info >/dev/null 2>&1 && [ "${ROOT}" = yes ] && priv docker info >/dev/null 2>&1; then DK_PRIV=yes; fi
dk() { if [ "${DK_PRIV}" = yes ]; then priv docker "$@"; else docker "$@"; fi; }
have() { command -v "$1" >/dev/null 2>&1; }

echo
echo '== 00 environment =='
say "root/sudo -n available: ${ROOT}"
cmd uname -a
if [ -r /etc/os-release ]; then say "$(grep -E '^PRETTY_NAME=' /etc/os-release)"; fi
TOOLS='iptables iptables-restore ip6tables ip6tables-restore iptables-save nft conntrack docker systemctl jq ss modprobe modinfo'
for t in ${TOOLS}; do
  if have "$t"; then say "found: $t"; else say "missing: $t"; fi
done
cmd iptables --version
cmd docker --version

# ---- 01/02 restore --test -------------------------------------------------------------------------------------------
restore_test() { # id family tool file marker
  local id="$1" fam="$2" tool="$3" file="$4"
  echo; echo "== ${id} ${fam} firewall file: ${tool} --test --noflush =="
  if [ ! -r "${file}" ]; then emit BLOCKED "${id}" "rule file not readable: ${file}"; return; fi
  say "file: ${file}"
  say "sha256: $(sha256sum "${file}" | cut -d' ' -f1)"
  say "rules: $(grep -c '^-A DOCKER-USER ' "${file}")"
  say "first three rules:"; grep '^-A DOCKER-USER ' "${file}" | head -3 | show
  if ! grep -q -- '--physdev-is-bridged' "${file}"; then emit FAIL "${id}" "${file} does not contain the tenant-to-tenant physdev rule: wrong or stale file, pass the RULES_DIR of the updated checkout"; return; fi
  local bin; bin="$(command -v "${tool}" 2>/dev/null || true)"
  if [ -z "${bin}" ] && [ -x "/usr/sbin/${tool}" ]; then bin="/usr/sbin/${tool}"; fi
  if [ -z "${bin}" ]; then emit BLOCKED "${id}" "${tool} not found"; return; fi
  if [ "${ROOT}" != yes ]; then emit BLOCKED "${id}" "needs root (sudo -n unavailable); not run"; return; fi
  local out rc
  out="$(priv "${bin}" --test --noflush "${file}" 2>&1)"; rc=$?
  say "exit code: ${rc}"
  if [ -n "${out}" ]; then printf '%s\n' "${out}" | show; fi
  if [ "${rc}" -eq 0 ]; then
    emit PASS "${id}" "${tool} --test --noflush accepted the file (userland parse and extension load only; the kernel module is checked in 03; nothing was committed)"
  else
    emit FAIL "${id}" "${tool} --test --noflush rejected the file (exit ${rc}) - do NOT install"
  fi
}
restore_test 01 IPv4 iptables-restore "${V4}"
restore_test 02 IPv6 ip6tables-restore "${V6}"

# ---- 03 xt_physdev --------------------------------------------------------------------------------------------------
echo; echo '== 03 xt_physdev availability =='
KREL="$(uname -r)"
loaded="$(grep -c '^xt_physdev ' /proc/modules 2>/dev/null || true)"
in_kernel="$(grep -c 'xt_physdev' "/lib/modules/${KREL}/modules.builtin" 2>/dev/null || true)"
kofile="$(find "/lib/modules/${KREL}" -name 'xt_physdev.ko*' 2>/dev/null | head -1)"
say "kernel: ${KREL}"
say "loaded now (lsmod): ${loaded:-0}   built in: ${in_kernel:-0}   module file: ${kofile:-none}"
if [ -r "/boot/config-${KREL}" ]; then grep -E 'CONFIG_NETFILTER_XT_MATCH_PHYSDEV=' "/boot/config-${KREL}" | show; fi
if have modprobe; then
  printf '    $ modprobe -n -v xt_physdev   (dry run, loads nothing)\n'
  modprobe -n -v xt_physdev 2>&1 | show
  modprobe -n xt_physdev >/dev/null 2>&1; mp_rc=$?
else
  mp_rc=127
fi
if [ -e /usr/lib/x86_64-linux-gnu/xtables/libxt_physdev.so ] || [ -e /usr/lib/xtables/libxt_physdev.so ]; then say "xtables userland extension libxt_physdev.so: present"; else say "xtables userland extension libxt_physdev.so: not found at the usual paths"; fi
if [ "${loaded:-0}" -ge 1 ] || [ "${in_kernel:-0}" -ge 1 ]; then
  emit PASS "03" "xt_physdev is loaded or built into the running kernel"
elif [ -n "${kofile}" ] && [ "${mp_rc}" -eq 0 ]; then
  emit PASS "03" "xt_physdev module file exists for the running kernel and a dry-run modprobe succeeds (it is not loaded yet; the kernel loads it on first use - only a real load proves it)"
elif [ -z "${kofile}" ]; then
  emit FAIL "03" "no xt_physdev module file for kernel ${KREL} and not built in: the physdev rule cannot load (policy would fail closed)"
else
  emit NOT\ VERIFIED "03" "module file present but dry-run modprobe did not succeed (rc ${mp_rc}); cannot conclude without loading it"
fi

# ---- 04 br_netfilter ------------------------------------------------------------------------------------------------
echo; echo '== 04 br_netfilter and bridge netfilter settings =='
brn="$(grep -c '^br_netfilter ' /proc/modules 2>/dev/null || true)"
say "br_netfilter loaded: ${brn:-0}"
for f in bridge-nf-call-iptables bridge-nf-call-ip6tables bridge-nf-call-arptables bridge-nf-filter-vlan-tagged; do
  if [ -r "/proc/sys/net/bridge/${f}" ]; then say "net.bridge.${f} = $(cat "/proc/sys/net/bridge/${f}")"; else say "net.bridge.${f}: not present (br_netfilter not loaded)"; fi
done
say "net.ipv4.ip_forward = $(cat /proc/sys/net/ipv4/ip_forward 2>/dev/null)"
say "net.ipv6.conf.all.forwarding = $(cat /proc/sys/net/ipv6/conf/all/forwarding 2>/dev/null)"
say "persisted settings mentioning bridge-nf / br_netfilter:"
grep -rsE 'br_netfilter|bridge-nf-call' /etc/modules-load.d /etc/sysctl.d /etc/sysctl.conf /usr/lib/sysctl.d /usr/lib/modules-load.d 2>/dev/null | show
if [ "${brn:-0}" -ge 1 ]; then
  emit PASS "04" "br_netfilter is loaded: same-bridge traffic traverses FORWARD and DOCKER-USER, so the physdev qualifier on the tenant-to-tenant rule is REQUIRED (bridge-nf-call-iptables shown above)"
else
  emit PASS "04" "br_netfilter is NOT loaded: same-bridge frames never reach DOCKER-USER; the physdev rule still matches exactly the routed cross-bridge case. Docker may load the module later - re-run if a network is created with enable_icc=false"
fi

# ---- 05 Docker forwarding chains and backend ------------------------------------------------------------------------
echo; echo '== 05 Docker forwarding chains and firewall backend =='
if have docker; then
  cmd dk version --format 'client={{.Client.Version}} server={{.Server.Version}} os/arch={{.Server.Os}}/{{.Server.Arch}}'
  printf '    $ docker info (firewall / runtime lines only)\n'
  dk info 2>&1 | grep -iE 'Server Version|Firewall|iptables|nftables|Storage Driver|Default Runtime|Live Restore|Cgroup (Driver|Version)|Security Options' | show
fi
if [ "${ROOT}" != yes ] || ! have iptables; then
  emit BLOCKED "05" "needs root and iptables to read the forwarding chains"
else
  ipt_ver="$(iptables --version 2>&1)"
  say "iptables: ${ipt_ver}"
  have update-alternatives && update-alternatives --query iptables 2>/dev/null | grep -E '^(Value|Status):' | show
  printf '    $ iptables -S FORWARD\n'; priv iptables -S FORWARD 2>&1 | show
  for c in DOCKER-FORWARD DOCKER-CT DOCKER-INTERNAL DOCKER-BRIDGE DOCKER DOCKER-USER; do
    printf '    $ iptables -S %s\n' "${c}"; priv iptables -S "${c}" 2>&1 | show
  done
  printf '    $ iptables -t raw -S PREROUTING\n'; priv iptables -t raw -S PREROUTING 2>&1 | show
  iso="$(priv iptables -S 2>/dev/null | grep -c 'DOCKER-ISOLATION')"
  say "DOCKER-ISOLATION-STAGE chains present: ${iso}"
  printf '    $ iptables -S DOCKER | grep -- "-j DROP"   (per-bridge cross-network drops)\n'
  priv iptables -S DOCKER 2>/dev/null | grep -- '-j DROP' | show
  have nft && { printf '    $ nft list tables\n'; priv nft list tables 2>&1 | show; }
  printf '    $ ip6tables -S DOCKER-USER\n'; priv ip6tables -S DOCKER-USER 2>&1 | show
  fwd="$(priv iptables -S FORWARD 2>/dev/null)"
  uidx="$(printf '%s\n' "${fwd}" | grep -n -- '-j DOCKER-USER' | head -1 | cut -d: -f1)"
  didx="$(printf '%s\n' "${fwd}" | grep -n -- '-j DOCKER-FORWARD' | head -1 | cut -d: -f1)"
  problems=""
  case "${ipt_ver}" in *nf_tables*) : ;; *) problems="${problems} backend-is-not-nf_tables;" ;; esac
  for c in DOCKER-FORWARD DOCKER-CT DOCKER-INTERNAL DOCKER-BRIDGE DOCKER DOCKER-USER; do priv iptables -S "${c}" >/dev/null 2>&1 || problems="${problems} missing-chain-${c};"; done
  [ "${iso:-0}" -eq 0 ] || problems="${problems} DOCKER-ISOLATION-chains-present;"
  if [ -z "${uidx}" ] || [ -z "${didx}" ] || [ "${uidx}" -ge "${didx}" ]; then problems="${problems} FORWARD-does-not-jump-to-DOCKER-USER-before-DOCKER-FORWARD;"; fi
  if [ -z "${problems}" ]; then
    emit PASS "05" "iptables-nft backend; FORWARD -> DOCKER-USER -> DOCKER-FORWARD -> {CT, INTERNAL, BRIDGE}; no DOCKER-ISOLATION-STAGE chains (Docker 29 layout)"
  else
    emit FAIL "05" "layout differs from the Docker 29 / iptables-nft design:${problems}"
  fi
fi

# ---- 06 Docker networks ---------------------------------------------------------------------------------------------
echo; echo '== 06 Docker networks and subnets =='
ip2int() { local IFS=.; set -- $1; echo $(( ($1 << 24) + ($2 << 16) + ($3 << 8) + $4 )); }
OTHER_WITH_CONTAINERS=""
if ! have docker; then
  emit BLOCKED "06" "docker not found"
elif ! dk info >/dev/null 2>&1; then
  emit BLOCKED "06" "cannot talk to the Docker daemon (not in the docker group and no sudo -n)"
else
  cmd dk network ls --format '{{.ID}}  {{.Name}}  {{.Driver}}  {{.Scope}}'
  infra_ok=no; infra_seen=no; issues=""
  declare -a RANGES=() NAMES=()
  while IFS= read -r id; do
    [ -n "${id}" ] || continue
    line="$(dk network inspect -f '{{.Name}}|{{.Driver}}|{{index .Options "com.docker.network.bridge.name"}}|{{range .IPAM.Config}}{{.Subnet}} {{end}}|internal={{.Internal}}|ipv6={{.EnableIPv6}}|containers={{len .Containers}}' "${id}" 2>&1)"
    say "${line}"
    IFS='|' read -r name driver brname subnets internal ipv6 ctrs <<<"${line}"
    ctrs="${ctrs#containers=}"
    case "${driver}" in bridge) : ;; *) continue ;; esac
    [ -n "${brname}" ] || brname="br-${id:0:12}"
    for sn in ${subnets}; do
      case "${sn}" in *:*) continue ;; esac
      a="$(ip2int "${sn%/*}")"; len="${sn#*/}"; size=$(( 1 << (32 - len) ))
      RANGES+=("${a} $(( a + size - 1 ))"); NAMES+=("${name}:${sn}")
    done
    if [ "${brname}" = awid-infra ]; then
      infra_seen=yes
      case " ${subnets} " in *" 172.30.0.0/24 "*) infra_ok=yes ;; *) issues="${issues} infra-net-subnet-is-'${subnets}'-not-172.30.0.0/24;" ;; esac
    elif [ "${brname:0:7}" = deploy- ]; then
      for sn in ${subnets}; do
        case "${sn}" in 172.31.*/2[4-9]|172.31.*/3[0-2]) : ;; *:*) : ;; *) issues="${issues} tenant-${name}-subnet-${sn}-outside-172.31.0.0/16-or-larger-than-/24;" ;; esac
      done
    elif [ "${name}" = host ] || [ "${name}" = none ]; then
      :
    elif [ "${ctrs:-0}" -gt 0 ]; then
      OTHER_WITH_CONTAINERS="${OTHER_WITH_CONTAINERS} ${name}(${brname},${ctrs})"
    fi
  done < <(dk network ls -q 2>/dev/null)
  n=${#RANGES[@]}
  for ((i = 0; i < n; i++)); do for ((j = i + 1; j < n; j++)); do
    read -r s1 e1 <<<"${RANGES[$i]}"; read -r s2 e2 <<<"${RANGES[$j]}"
    if [ "${s1}" -le "${e2}" ] && [ "${s2}" -le "${e1}" ]; then issues="${issues} overlap:${NAMES[$i]}~${NAMES[$j]};"; fi
  done; done
  printf '    $ ip -br link show type bridge\n'; ip -br link show type bridge 2>&1 | show
  printf '    $ ip -br addr show (bridge interfaces)\n'; ip -br addr show 2>&1 | grep -E '^(docker0|awid-infra|deploy-|br-)' | show
  [ -z "${OTHER_WITH_CONTAINERS}" ] || issues="${issues} containers-on-non-AWID-bridges:${OTHER_WITH_CONTAINERS} (traffic into a tenant bridge from these is NOT matched by DOCKER-USER - runbook check (o));"
  if [ "${infra_seen}" = no ]; then
    emit NOT\ VERIFIED "06" "no awid-infra bridge network found: the base stack is not up, so the address plan could not be verified against it.${issues}"
  elif [ -z "${issues}" ] && [ "${infra_ok}" = yes ]; then
    emit PASS "06" "awid-infra = 172.30.0.0/24; every tenant network is deploy-* inside 172.31.0.0/16 (<= /24); no overlaps; no containers on other bridges"
  else
    emit FAIL "06" "${issues}"
  fi
fi

# ---- 07 conntrack ---------------------------------------------------------------------------------------------------
echo; echo '== 07 conntrack: flows touching the tenant (172.31/16) and infrastructure (172.30/16) ranges =='
CT_CROSS=0; CT_TI=0; CT_READ=no
if [ "${ROOT}" != yes ]; then
  emit BLOCKED "07" "needs root to read conntrack"
else
  say "nf_conntrack_count=$(cat /proc/sys/net/netfilter/nf_conntrack_count 2>/dev/null)  nf_conntrack_max=$(cat /proc/sys/net/netfilter/nf_conntrack_max 2>/dev/null)"
  say "nf_conntrack_tcp_timeout_established=$(cat /proc/sys/net/netfilter/nf_conntrack_tcp_timeout_established 2>/dev/null) s (an established flow outlives a rule reload for this long when idle)"
  if have conntrack; then src_desc="conntrack -L"; ct_src() { priv conntrack -L 2>/dev/null; }
  elif priv test -r /proc/net/nf_conntrack; then src_desc="/proc/net/nf_conntrack"; ct_src() { priv cat /proc/net/nf_conntrack 2>/dev/null; }
  else src_desc=""; fi
  if [ -z "${src_desc}" ]; then
    emit BLOCKED "07" "neither the conntrack tool nor /proc/net/nf_conntrack is readable (the tool is not installed; installing it is out of scope)"
  else
    say "source: ${src_desc}.  Interfaces are not recorded in conntrack; flows are classified by address: tenant /24 = one deployment, 172.30.x = infra."
    say "Only internal (172.30/172.31) endpoints are printed; external client addresses are never shown."
    ct_out="$(ct_src | awk '
      function reset(   k) { split("", ep); split("", tk); tn = 0; infra = 0 }
      {
        reset()
        for (i = 1; i <= NF; i++) if ($i ~ /^(src|dst)=/) { v = substr($i, 5); if (v ~ /^172\.3[01]\./) ep[v] = 1 }
        for (v in ep) { split(v, o, "."); if (o[2] == 30) infra = 1; else if (!(o[3] in tk)) { tk[o[3]] = 1; tn++ } }
        total++
        if (tn + infra == 0) next
        internal++
        state = "-"
        for (i = 1; i <= NF; i++) if ($i ~ /^\[?(ESTABLISHED|SYN_SENT|SYN_RECV|FIN_WAIT|CLOSE_WAIT|LAST_ACK|TIME_WAIT|CLOSE|UNREPLIED)\]?$/) { state = $i; break }
        list = ""; for (v in ep) list = list " " v
        if (tn >= 2) { cross++; if (cross <= 20) printf("SAMPLE cross-tenant   %s%s\n", state, list) }
        else if (tn >= 1 && infra) { ti++; if (ti <= 20) printf("SAMPLE tenant<->infra %s%s\n", state, list) }
        else if (tn == 1) tenant_only++
        else infra_only++
        if ($0 ~ /dport=(80|443) / && infra && !tn) { split($0, parts, " "); for (i = 1; i <= NF; i++) if ($i ~ /^src=/) { clients[$i] = 1; break } }
      }
      END {
        nc = 0; for (c in clients) nc++
        printf("COUNTS total=%d internal=%d cross_tenant=%d tenant_infra=%d tenant_only=%d infra_only=%d ingress_client_addresses=%d\n", total, internal, cross, ti, tenant_only, infra_only, nc)
      }')"
    printf '%s\n' "${ct_out}" | grep '^SAMPLE' | show
    counts="$(printf '%s\n' "${ct_out}" | grep '^COUNTS')"
    say "${counts}"
    CT_READ=yes
    CT_CROSS="$(printf '%s' "${counts}" | sed -n 's/.*cross_tenant=\([0-9]*\).*/\1/p')"
    CT_TI="$(printf '%s' "${counts}" | sed -n 's/.* tenant_infra=\([0-9]*\).*/\1/p')"
    CT_INGRESS="$(printf '%s' "${counts}" | sed -n 's/.*ingress_client_addresses=\([0-9]*\).*/\1/p')"
    if [ "${CT_CROSS:-0}" -eq 0 ] && [ "${CT_TI:-0}" -eq 0 ]; then
      emit PASS "07" "no conntrack entry crosses a tenant/tenant or tenant/infra boundary: nothing is at risk of surviving (or being cut by) the new rules 0/0b"
    else
      emit FAIL "07" "cross_tenant=${CT_CROSS} tenant_infra=${CT_TI}: flows across a boundary the new policy forbids. Rules 0/0b will cut them on their next packet (intended). tenant<->infra entries with source 172.30.x toward a 172.31.x address also mean Caddy is routing (not attached to the tenant network) - M2 conflict 4"
    fi
  fi
fi

# ---- 08 current rules, order, counters ------------------------------------------------------------------------------
echo; echo '== 08 current DOCKER-USER rules, order and packet counters =='
if [ "${ROOT}" != yes ] || ! have iptables; then
  emit BLOCKED "08" "needs root and iptables"
else
  n4="$(priv iptables -S DOCKER-USER 2>/dev/null | grep -c '^-A DOCKER-USER ')"
  n6="$(priv ip6tables -S DOCKER-USER 2>/dev/null | grep -c '^-A DOCKER-USER ')"
  new4="$(grep -c '^-A DOCKER-USER ' "${V4}" 2>/dev/null)"; new6="$(grep -c '^-A DOCKER-USER ' "${V6}" 2>/dev/null)"
  say "installed IPv4 rules: ${n4} (updated file: ${new4})   installed IPv6 rules: ${n6} (updated file: ${new6})"
  printf '    $ iptables -L DOCKER-USER -nvx --line-numbers\n'; priv iptables -L DOCKER-USER -nvx --line-numbers 2>&1 | show
  printf '    $ ip6tables -L DOCKER-USER -nvx --line-numbers\n'; priv ip6tables -L DOCKER-USER -nvx --line-numbers 2>&1 | show
  norm() { sed 's/ESTABLISHED,RELATED/RELATED,ESTABLISHED/'; }
  inst="$(priv iptables -S DOCKER-USER 2>/dev/null | grep '^-A DOCKER-USER ' | norm)"
  want="$(grep '^-A DOCKER-USER ' "${V4}" 2>/dev/null | norm)"
  say "difference installed (<) vs updated file (>), IPv4:"
  diff <(printf '%s\n' "${inst}") <(printf '%s\n' "${want}") | show
  say "fingerprint of every IPv4 rule outside DOCKER-USER (compare after install; Docker rules legitimately change when containers start): $(priv iptables -S 2>/dev/null | grep -v 'DOCKER-USER' | sha256sum | cut -c1-16)"
  say "fingerprint of every IPv6 rule outside DOCKER-USER: $(priv ip6tables -S 2>/dev/null | grep -v 'DOCKER-USER' | sha256sum | cut -c1-16)"
  if [ "${n4}" -eq 0 ]; then
    emit FAIL "08" "DOCKER-USER is empty or missing: container traffic is currently NOT filtered by any AWID policy"
  elif [ "${inst}" = "${want}" ]; then
    emit PASS "08" "installed IPv4 DOCKER-USER already equals the updated file (${n4} rules)"
  else
    emit PASS "08" "an earlier policy is installed (${n4} rules; updated file has ${new4}); counters above show what it matches. The diff above is what the install will change"
  fi
fi

# ---- 09 systemd lifecycle -------------------------------------------------------------------------------------------
echo; echo '== 09 systemd firewall units and Docker restart configuration =='
if ! have systemctl; then
  emit BLOCKED "09" "systemctl not found"
else
  for u in awid-docker-firewall-preload awid-docker-firewall awid-runtime docker; do
    say "${u}: enabled=$(systemctl is-enabled "${u}.service" 2>&1 | head -1)  active=$(systemctl is-active "${u}.service" 2>&1 | head -1)"
  done
  for u in awid-docker-firewall-preload awid-docker-firewall awid-runtime; do
    if systemctl cat "${u}.service" >/dev/null 2>&1; then
      printf '    $ systemctl show %s.service -p Before -p After -p Requires -p Wants -p PartOf -p WantedBy\n' "${u}"
      systemctl show "${u}.service" -p Before -p After -p Requires -p Wants -p PartOf -p WantedBy 2>&1 | show
    fi
  done
  printf '    $ systemctl show docker.service -p Type -p Restart -p FragmentPath -p DropInPaths -p ExecStartPost\n'
  systemctl show docker.service -p Type -p Restart -p FragmentPath -p DropInPaths -p ExecStartPost 2>&1 | show
  say "drop-in directory:"; ls -l /etc/systemd/system/docker.service.d 2>&1 | show
  say "installed unit files vs the repository copies (differences listed):"
  for pair in "awid-docker-firewall-preload.service:${SCRIPT_DIR}/awid-docker-firewall-preload.service" "awid-docker-firewall.service:${SCRIPT_DIR}/awid-docker-firewall.service" "docker.service.d/awid-firewall.conf:${SCRIPT_DIR}/awid-docker-service-dropin.conf"; do
    inst="/etc/systemd/system/${pair%%:*}"; repo="${pair#*:}"
    if [ ! -e "${inst}" ]; then say "  NOT INSTALLED: ${inst}"; elif [ ! -r "${repo}" ]; then say "  installed, repository copy not provided so NOT COMPARED: ${inst}"; elif cmp -s "${inst}" "${repo}"; then say "  identical: ${inst}"; else say "  DIFFERS:   ${inst}"; fi
  done
  say "containers' restart policies (these restart at boot before any post-Docker unit can run):"
  dk ps -aq 2>/dev/null | while read -r cid; do [ -n "${cid}" ] && dk inspect -f '  {{.Name}} restart={{.HostConfig.RestartPolicy.Name}}' "${cid}" 2>/dev/null; done | show
  say "persistence managers that could re-load an older ruleset at boot:"
  for p in iptables-persistent netfilter-persistent ufw firewalld; do
    if dpkg -s "${p}" >/dev/null 2>&1; then say "  package present: ${p} (enabled=$(systemctl is-enabled "${p}.service" 2>&1 | head -1))"; fi
  done
  if [ -r /etc/docker/daemon.json ]; then
    if grep -qiE 'auth|password|token|secret' /etc/docker/daemon.json; then say "/etc/docker/daemon.json: contains credential-like keys, NOT printed"; elif have jq; then say "/etc/docker/daemon.json:"; jq -c '.' /etc/docker/daemon.json 2>&1 | show; else say "/etc/docker/daemon.json present (jq missing, not printed)"; fi
  else
    say "/etc/docker/daemon.json: absent"
  fi
  if systemctl cat awid-docker-firewall-preload.service >/dev/null 2>&1 && systemctl cat awid-docker-firewall.service >/dev/null 2>&1 && [ -e /etc/systemd/system/docker.service.d/awid-firewall.conf ]; then
    emit PASS "09" "the three-part lifecycle (pre-load unit, post-start unit, docker drop-in) is installed; see the diff lines above for drift from the repository"
  else
    emit FAIL "09" "the firewall lifecycle is not (fully) installed yet: pre-load unit, post-start unit and docker.service drop-in are required (expected before the first install). Whether systemd really orders and re-runs them cannot be verified without installing: NOT VERIFIED until runbook section 7 checks (g)-(j3)"
  fi
fi

# ---- 10 workloads that a reload could affect ------------------------------------------------------------------------
echo; echo '== 10 workloads and testers that a firewall reload could affect =='
if ! have docker || ! dk info >/dev/null 2>&1; then
  emit BLOCKED "10" "cannot talk to the Docker daemon"
else
  cmd dk ps --format 'table {{.Names}}\t{{.Image}}\t{{.Status}}\t{{.Ports}}'
  say "networks per container:"
  dk ps -q 2>/dev/null | while read -r cid; do [ -n "${cid}" ] && dk inspect -f '  {{.Name}} -> {{range $k, $v := .NetworkSettings.Networks}}{{$k}}({{$v.IPAddress}}) {{end}}' "${cid}" 2>/dev/null; done | show
  say "reload semantics (from the rule files): one iptables-restore --noflush transaction replaces only DOCKER-USER; no packet sees an empty chain; established flows keep being accepted"
  say "(rule 1) except flows across a tenant/tenant or tenant/infra boundary, which rules 0/0b now cut. Host-originated traffic (SSH, Runtime Manager health"
  say "checks, Docker API) never traverses DOCKER-USER. Public 80/443 ingress to Caddy keeps flowing (rule 4 + conntrack)."
  say "flows by external clients through Caddy right now (distinct client addresses, not shown): ${CT_INGRESS:-unknown}"
  if [ "${CT_READ}" != yes ]; then
    emit NOT\ VERIFIED "10" "conntrack could not be read (check 07), so established-flow impact is unknown. Container list above shows the workloads"
  elif [ "${CT_CROSS:-0}" -eq 0 ] && [ "${CT_TI:-0}" -eq 0 ] && [ -z "${OTHER_WITH_CONTAINERS}" ]; then
    emit PASS "10" "no boundary-crossing established flow and nothing on non-AWID bridges: a reload would not interrupt any observed flow. Confirm with the owners of any external tester before installing (this script cannot see who they are)"
  else
    emit FAIL "10" "reload impact: cross_tenant=${CT_CROSS:-0} tenant_infra=${CT_TI:-0} established flows would be cut; non-AWID bridges with containers:${OTHER_WITH_CONTAINERS:- none}"
  fi
fi

# ---- summary --------------------------------------------------------------------------------------------------------
echo; echo '== SUMMARY =='
for row in "${SUMMARY[@]}"; do IFS='|' read -r st id title <<<"${row}"; printf '  %-13s %s  %s\n' "${st}" "${id}" "${title:0:110}"; done
echo
echo 'Nothing was changed on this host. Not covered by reading state (needs the install and runbook section 7 (g)-(o)): systemd ordering at boot and on Docker restart/crash, no exposure window during a reload, the physdev match behaviour in the kernel, container DNS, cross-network and Caddy connectivity.'
exit 0
