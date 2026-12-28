#!/bin/sh
# The scene of the README's first picture (TOOLING.md "The README's pictures"),
# on the test server, as root: real programs for shot.ps1's three tabs, in
# ~sshtest/shot. btop is only unpacked there, not installed.
#   sh scene.sh            sets it up
#   sh scene.sh --remove   takes it away
set -e
home=/home/sshtest/shot
rm -rf "$home"
[ "$1" = --remove ] && exit 0
mkdir -p "$home/config/btop" "$home/src"
cd "$home"

# apt's own user cannot write here; the package is checked against apt's lists as always.
apt-get -o APT::Sandbox::User=root download btop
dpkg -x btop_*.deb unpacked
mv unpacked/usr/bin/btop unpacked/usr/share/btop/themes/tokyo-night.theme .
rm -r unpacked btop_*.deb
git clone -q --bare --single-branch --filter=tree:0 https://scm.safehex.se/bmr/glitchpipe.git repo.git
git -C repo.git show HEAD:src/Ssh.App/AllowList.cs > src/AllowList.cs

cat > config/btop/btop.conf <<E
color_theme = "$home/tokyo-night.theme"
theme_background = False
truecolor = True
update_ms = 250
shown_boxes = "cpu net proc"
proc_sorting = "cpu lazy"
graph_symbol = "braille"
E

cat > vimrc <<'E'
set nocompatible termguicolors number cursorline laststatus=2 noshowmode ruler nomodeline nowrap noswapfile viminfo= shortmess+=I
syntax on
filetype plugin on
set background=dark
colorscheme catppuccin
set statusline=%#PmenuSel#\ NORMAL\ %#StatusLine#\ %f%=%y\ \ %l:%c\ \ %p%%\ 
E

cat > code.sh <<E
#!/bin/sh
export LANG=C.UTF-8 COLORTERM=truecolor
cd $home/src && exec vim -u $home/vimrc +40 AllowList.cs
E

# btop over some real work in waves, so that its graphs show something; the
# work ends by itself.
cat > top.sh <<E
#!/bin/sh
export LANG=C.UTF-8 COLORTERM=truecolor XDG_CONFIG_HOME=$home/config
end=\$((\$(date +%s) + 45))
while [ \$(date +%s) -lt \$end ]; do
    nice openssl speed -seconds 2 -evp aes-256-gcm
    nice gzip -9 < $home/btop
    sleep 1
done > /dev/null 2>&1 &
exec $home/btop --force-utf --filter sshtest
E

# The project's history as a graph, cut to the terminal's width and height.
cat > graph.sh <<E
#!/bin/sh
export LANG=C.UTF-8
printf '\033[?25l'
git -C $home/repo.git --no-pager log --graph --color=always --date=format:%d.%m. -n 90 \\
    --format='%C(yellow)%h%C(reset) %C(cyan)%ad%C(reset)%C(auto)%d%C(reset) %s' |
    COLUMNS=\$(tput cols) LINES=\$(tput lines) python3 $home/fit.py
exec sleep 120
E

cat > fit.py <<'E'
# Cuts coloured lines at the terminal's width, with an ellipsis, and stops at its height.
import re, shutil, sys
width, height = shutil.get_terminal_size()
colour = re.compile(r'(\x1b\[[0-9;]*m)')
for number, line in enumerate(sys.stdin):
    if number >= height - 1:
        break
    parts = colour.split(line.rstrip('\n'))
    long = sum(map(len, parts[::2])) > width - 1
    room = width - 2 if long else width
    out = ''
    for index, part in enumerate(parts):
        out += part if index % 2 else part[:max(room, 0)]
        room -= 0 if index % 2 else len(part)
    print(out + ('\x1b[90m…' if long else '') + '\x1b[m')
E

chmod +x code.sh top.sh graph.sh
chown -R sshtest:sshtest .
