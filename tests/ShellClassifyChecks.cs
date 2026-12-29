using EmuWarden;

/// <summary>命令读写分类：一行一种写法。R 只读并行放行，W 写入占位（认不出的也算写入）。</summary>
static class ShellClassifyChecks
{
    static readonly (char Want, string Commands)[] Cases =
    {
        // 审查发现 E1：常见的读命令，以前被判成写入
        ('R', """
            cmd clipboard get
            pm list packages -3
            dumpsys activity activities
            uiautomator dump /data/local/tmp/emuwarden-abc.xml >/dev/null 2>&1; cat /data/local/tmp/emuwarden-abc.xml; rm -f /data/local/tmp/emuwarden-abc.xml
            ps -A 2>&1
            ls /sdcard 2>&1 | head -5
            cat /proc/meminfo; getprop ro.serialno
            cd /sdcard && ls -la
            ls /a || ls /b
            grep -r foo /sdcard
            find /sdcard -name '*.apk' -type f
            echo hello
            echo a; echo b
            uiautomator dump /sdcard/ui.xml
            uiautomator dump --compressed /data/local/tmp/x.xml; true
            uiautomator dump /sdcard/ui.xml >/dev/null 2>&1 && cat /sdcard/ui.xml
            test -f /sdcard/a && echo yes
            [ -d /sdcard ] && echo yes
            cmd package list packages -3
            cmd package resolve-activity --brief com.example.game
            run-as com.example.game cat files/save.json
            run-as com.example.game ls -la files
            true
            """),
        // 读界面的老写法：三处原文照抄（main 上自带的读屏、observe.py、verify.py 的 login_elements），再加几种同类的
        ('R', """
            rm -f /data/local/tmp/emuwarden-ui.xml; uiautomator dump --compressed /data/local/tmp/emuwarden-ui.xml; true
            rm -f /data/local/tmp/codex-ui.xml; uiautomator dump --compressed /data/local/tmp/codex-ui.xml; true
            rm -f /data/local/tmp/app-verify-login.xml; uiautomator dump --compressed /data/local/tmp/app-verify-login.xml >/dev/null 2>&1; cat /data/local/tmp/app-verify-login.xml 2>/dev/null; rm -f /data/local/tmp/app-verify-login.xml
            uiautomator dump /data/local/tmp/a.xml && cat /data/local/tmp/a.xml; rm -f /data/local/tmp/a.xml
            su 0 sh -c 'rm -f /data/local/tmp/a.xml; uiautomator dump /data/local/tmp/a.xml'
            """),
        // 只放过它自己那一个文件，别的删除照旧算写
        ('W', """
            rm -f /data/local/tmp/a.xml
            cmd clipboard set 'a; b'
            cmd clipboard get extra
            cmd clipboard get; pm clear com.example
            pm install -r -S 123 -
            pm uninstall com.example
            am force-stop com.example
            am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p com.example
            rm -f /data/local/tmp/b.xml; uiautomator dump /data/local/tmp/a.xml
            rm -f /data/local/tmp/a.xml /data/local/tmp/b.xml; uiautomator dump /data/local/tmp/a.xml
            rm -f /data/local/tmp/a.xml /sdcard/b; uiautomator dump /data/local/tmp/a.xml
            rm -rf /data/local/tmp/a.xml; uiautomator dump /data/local/tmp/a.xml
            rm -f /data/local/tmp/*.xml; uiautomator dump /data/local/tmp/*.xml
            rm -f /data/local/tmp/$f.xml; uiautomator dump /data/local/tmp/$f.xml
            rm -f /data/local/tmp/{a,b}.xml; uiautomator dump /data/local/tmp/{a,b}.xml
            rm -f /data/local/tmp/../a.xml; uiautomator dump /data/local/tmp/../a.xml
            rm -f /data/local/tmp/d/a.xml; uiautomator dump /data/local/tmp/d/a.xml
            rm -f /data/local/tmp/a.txt; uiautomator dump /data/local/tmp/a.txt
            rm -f /sdcard/a.xml; uiautomator dump /sdcard/a.xml
            rm -f /data/local/tmp/a.xml; echo uiautomator dump /data/local/tmp/a.xml
            rm -f /data/local/tmp/a.xml; uiautomator dump /data/local/tmp/a.xml; input tap 1 2
            rm -f /data/local/tmp/a.xml > /sdcard/b; uiautomator dump /data/local/tmp/a.xml
            uiautomator dump /data/local/tmp/a.xml; echo x | xargs rm -f /data/local/tmp/a.xml
            """),
        // 不算写的重定向
        ('R', """
            ls 2>/dev/null
            ls >/dev/null 2>&1
            ls 1>&2
            ls >&-
            wc -l < /sdcard/a.txt
            cat 0</sdcard/a.txt
            """),
        // 引号里的分隔符、转义、注释、命令替换、嵌套外壳、多重管道
        ('R', """
            echo 'a; input tap 1 2'
            echo "a && rm -rf /"
            echo a\;b
            grep 'a|b>c' /sdcard/a.txt | wc -l
            ls # ; rm -rf /
            cat /proc/$(pidof com.example.game)/maps | grep libil2cpp | head -3 | cut -d' ' -f1
            cat /proc/`pidof com.example.game`/status
            for p in $(pidof com.example.game); do cat /proc/$p/maps; done
            if [ -f /sdcard/a ]; then cat /sdcard/a; else echo none; fi
            (cd /sdcard; ls) | sort -u
            dd if=/proc/1234/mem bs=4096 skip=$((0x1000/4096)) count=1 2>/dev/null
            p=$(pidof com.example.game); cat /proc/$p/maps | grep "$p"
            su -c 'cat /data/a; ls /data'
            su 0 sh -c "cat /data/a | grep 'x;y'"
            su root sh -c 'su 0 ls /data'
            su 0 cat /data/a
            su -c "cat /proc/$(pidof com.example.game)/maps"
            sh -c "sh -c 'ls /sdcard; id'"
            toybox ls /sdcard
            /system/bin/ls /sdcard
            timeout 5 cat /proc/1/maps
            ps -A | awk '{print $2}' | xargs echo
            exec logcat -d
            LANG=C ls
            """),
        // 带参数才知道读写的，读的这一面
        ('R', """
            dumpsys battery
            dumpsys activity activities | grep -E 'mResumed|mFocused'
            dumpsys package com.example.game
            date
            date +%s
            date '+%F %T'
            date -d @1700000000 +%F
            sort -k2 -t: /sdcard/a
            sed -n '1,5p' /sdcard/a
            sed -n -e '/w x/p' -e '$p' /sdcard/a
            sed -ne '/a/,/b/{s/x w y/z/g;p}' /sdcard/a
            sed 's|/w |x|;/^$/d' /sdcard/w
            sed '1!G;h;$!d' /sdcard/a
            uniq -c
            sort /sdcard/a | uniq -c | sort -rn
            uniq -f 1 /sdcard/a
            xxd -l 64 /sdcard/a
            dumpsys deviceidle whitelist
            sed 's/a/b/' /sdcard/a
            awk '$3 > 100 {print $1}' /sdcard/a
            awk '{print $1 > "/dev/stderr"}' /sdcard/a
            awk -F: -v n=3 '$1 == n || $2 > 5 {print $2}' /system/build.prop
            awk '/"/{print $2}' /sdcard/a
            sed 's/[^/]*$//' /sdcard/a
            sed 's/[[:space:]]*$//;s/[]w]/x/' /sdcard/a
            logcat --buffer main --pid 12 -d
            logcat --format brief -d
            dumpsys procstats --hours 3
            dumpsys activity processes
            find /sdcard -maxdepth 1 -name 'a?' -newer /sdcard/b
            settings get global $key
            pm path $pkg
            run-as $pkg cat files/a
            echo ${x:-abc} "${x:-abc}" "${x%.*}"
            ls /sdcard | xargs -I{} cat {}
            ls /sdcard | xargs grep foo
            settings get global adb_enabled
            settings --user 0 get secure x
            pm list packages
            pm path com.example.game
            wm size
            wm density
            dd if=/proc/12/mem bs=1 count=1
            ss -tlnp
            """),
        // 审查发现 E2：以前被当成只读放过去的写入
        ('W', """
            ls & input tap 1 2
            getprop & rm /sdcard/a
            dumpsys battery set level 5
            dumpsys battery unplug
            dumpsys battery reset
            dumpsys deviceidle force-idle
            dumpsys deviceidle enable
            dumpsys deviceidle whitelist +com.example.game
            dumpsys batterystats --reset
            dumpsys batterystats --write
            date 010112002026
            date -s 2026-01-01
            date -us 2026-01-01
            sort -o /sdcard/b /sdcard/a
            sort -uo /sdcard/b /sdcard/a
            """),
        ('W', """
            sed -i 's/a/b/' /sdcard/a
            sed -i.bak 's/a/b/' /sdcard/a
            sed -n 'w /sdcard/b' /sdcard/a
            sed -n '1w /sdcard/b' /sdcard/a
            sed -n '$w /sdcard/b' /sdcard/a
            sed -n '1,5w b' /sdcard/a
            sed -n '/pat/ w b' /sdcard/a
            sed -n 'w/sdcard/b' /sdcard/a
            sed -n 's/a/b/gw /sdcard/b' /sdcard/a
            sed -n -e p -e 'w b' /sdcard/a
            sed '1e input tap 1 2' /sdcard/a
            uniq -c /sdcard/a /sdcard/b
            xxd -p /sdcard/a /sdcard/b
            dumpsys deviceidle whitelist -com.example.game
            env -S 'input tap 1 2'
            awk 'BEGIN{system("input tap 1 2")}'
            awk '{print $1 > "/sdcard/b"}' /sdcard/a
            awk '{print $1 | "sh"}' /sdcard/a
            awk 'BEGIN{"id" | getline x}'
            awk -f /sdcard/a.awk
            find /sdcard -name '*.tmp' -delete
            find /sdcard -exec rm {} ;
            find /sdcard -ok rm {} ;
            dd if=/dev/zero of=/sdcard/a
            uniq /sdcard/a /sdcard/b
            settings put global a 1
            settings delete global a
            pm clear com.example.game
            cmd package install-existing com.example.game
            cmd statusbar expand-notifications
            cmd package
            """),
        // 验收发现 1：awk 的引号、正则混着写
        ('W', """
            awk '/"/{print $0 > "/sdcard/x"}' f
            awk '/"/{system("rm -rf /sdcard/a")}' f
            awk 'BEGIN{print "rm /sdcard/a" | ("sh")}'
            awk '{print "a->b", $1 > "/dev/stderr"}' /sdcard/a
            awk '{print ";" > "/sdcard/x"}' f
            awk '{printf("%s\n", $1) >> "/sdcard/x"}' f
            awk '{print $1 >"/dev/null" ".x"}' f
            awk '{print > "/dev/null"; print > "/sdcard/x"}' f
            awk '{print $1 | cmd}' f
            awk '{print $1 |& "sh"}' f
            awk 'BEGIN{c="id"; c | getline x}'
            awk 'BEGIN{f="sys" "tem"; @f("id")}'
            awk 'BEGIN{system ("id")}'
            awk -F '"' '{system($2)}' f
            awk -v x=1 '{print x > "/sdcard/x"}' f
            awk -- '{print > "/sdcard/x"}' f
            awk -e '{print' -e '> "/sdcard/x"}' f
            awk -W exec /sdcard/a.awk
            awk "{print $x}" f
            awk $prog f
            """),
        // 验收发现 2：看参数才知道读写的，参数定不了
        ('W', """
            X=-delete; find /sdcard/a $X
            for f in -delete; do find /sdcard/a $f; done
            c=-c; logcat $c
            dumpsys battery $op
            echo -delete | xargs find /sdcard/a
            echo -c | xargs logcat
            find /sdcard/a "$X"
            find /sdcard/a ${X}
            find /sdcard/a ${X:--delete}
            find /sdcard/a $(echo -delete)
            find /sdcard/a `echo -delete`
            find /sdcard/a -$x
            find /sdcard/a {-delete,-print}
            find /sdcard/a "$@"
            set -- -delete; find /sdcard/a $1
            find /sdcard/a $'-delete'
            find /sdcard/a $'-del\x65te'
            """),
        ('W', """
            date $d
            date -s "$d"
            sort $o /sdcard/b /sdcard/a
            sed $s /sdcard/a
            sed "s/a/$b/" /sdcard/a
            sed -n "$n p" /sdcard/a
            uniq $a
            uniq /sdcard/a*
            uniq {/sdcard/a,/sdcard/b}
            dd $x
            dd {if=/sdcard/a,of=/sdcard/b}
            p=$(pidof com.example.game); dd if=/proc/$p/mem bs=4096 skip=$((0x1000/4096)) count=1 2>/dev/null
            ss $k
            dmesg $c
            logcat -d "$(echo -c)"
            settings $x
            settings --user $u get a
            settings {put,global,a,1}
            pm $x list
            pm -$x list
            cmd package $x
            wm size $s
            wm $x
            uiautomator $x
            """),
        // 外壳层层套着，变量在外层就换掉了
        ('W', """
            sh -c "find /sdcard/a $X"
            sh -c "find /sdcard/a '$X'"
            sh -c 'find /sdcard/a $1' _ -delete
            su -c "logcat $c"
            su 0 find /sdcard/a $X
            su 0 sh -c 'dumpsys battery $op'
            su $u -c 'ls'
            su -s $sh -c 'ls'
            toybox find /sdcard/a $X
            run-as com.example.game find . $X
            run-as com.example.game sort $X
            timeout $t ls
            timeout 5 find /sdcard/a $X
            env $x ls
            env A=$x ls
            nice -n $x ls
            command $x
            echo a | xargs -I{} find {} -name x
            echo a | xargs -I % find % -name x
            echo a | xargs -i find {} -name x
            echo a | xargs --replace=@ sh -c 'find @'
            echo a | xargs -I{} sh -c 'logcat {}'
            echo a | xargs $x ls
            echo a | xargs uniq
            echo a | xargs dumpsys
            echo a | xargs settings
            echo a | xargs wm size
            echo a | xargs sh -c
            echo a | xargs su 0
            echo a | xargs toybox
            echo a | xargs timeout 5
            find /sdcard | xargs sed -n 1p
            """),
        // 验收发现 3、4：各家 shell 收尾不一样的写法，藏在里面的命令
        ('W', """
            ls &>/dev/null rm -rf /sdcard/a
            ls &>/dev/null
            ls &>>/dev/null
            sh -c 'ls &>/dev/null rm -rf /sdcard/a'
            echo "${x:-'$(rm -rf /sdcard/a)'}"
            echo "${x:-'`rm -rf /sdcard/a`'}"
            echo "${x:-"$(rm -rf /sdcard/a)"}"
            echo ${x:-$(rm -rf /sdcard/a)}
            echo ${x:-"'$(rm -rf /sdcard/a)'"}
            echo "${x:-${y:-'$(rm -rf /sdcard/a)'}}"
            echo "${x#'"'}";rm -rf /sdcard/a;echo "a"}"
            echo ${ rm -rf /sdcard/a;}
            echo ${|rm -rf /sdcard/a;}
            echo "${ rm -rf /sdcard/a;}"
            echo "`echo \"'\"; rm -rf /sdcard/a; \"'\"`"
            echo $'a\'; rm -rf /sdcard/a; echo '
            echo $((echo a); rm -rf /sdcard/a)
            echo $((1;$(rm -rf /sdcard/a)))
            cat < $(rm -rf /sdcard/a)
            """),
        ('W', """
            logcat --buffer-size 1M
            logcat --buffer-size=1M
            logcat --clear
            logcat --cl
            logcat --prune ''
            logcat --file /sdcard/a
            logcat -Hc
            dumpsys procstats --commit
            dumpsys activity set-debug-app
            dumpsys activity clear-debug-app
            dumpsys procstats --start-testing
            dumpsys SurfaceFlinger --latency-clear
            dumpsys input_method tracing start
            sort --output=/sdcard/b /sdcard/a
            sort --out=/sdcard/b /sdcard/a
            sort --compress-program=/sdcard/x /sdcard/a
            sed --in-place s/a/b/ /sdcard/a
            sed --in s/a/b/ /sdcard/a
            date --set 2026-01-01
            dmesg -c
            dmesg -Tc
            dmesg --clear
            dmesg -n 1
            ss -K dst 1.1.1.1
            ss -D /sdcard/a
            sed 's/[\]/x/;w /sdcard/b' /sdcard/a
            sed -n '/[]/]/w /sdcard/b' /sdcard/a
            sed -n '/[[:space:]/p#]/w /sdcard/b' /sdcard/a
            """),
        // 藏在各种位置的写入
        ('W', """
            ls; rm -f /sdcard/a
            ls && input tap 1 2
            ls || input tap 1 2
            ls | tee /sdcard/b
            ps | xargs kill
            echo $(input tap 1 2)
            echo "x $(rm /sdcard/a) y"
            echo `input tap 1 2`
            echo $((1 + $(input tap 1 2)))
            echo ${x:-$(input tap 1 2)}
            (input tap 1 2)
            { input tap 1 2; }
            for i in 1 2; do input tap 1 $i; done
            if true; then input tap 1 2; fi
            su -c 'ls; input tap 1 2'
            su 0 input tap 1 2
            sh -c "sh -c 'input tap 1 2'"
            sh -c 'ls > /sdcard/b'
            run-as com.example.game rm files/save.json
            X=1 rm /sdcard/a
            exec input tap 1 2
            timeout 5 input tap 1 2
            nohup input tap 1 2
            """),
        ('W', """
            cat /a > /sdcard/b
            cat /a >> /sdcard/b
            cat /a >| /sdcard/b
            ls &> /sdcard/b
            ls 2> /sdcard/err
            ls >& /sdcard/b
            > /sdcard/b
            cat /a > $OUT
            """),
        // 认不出：不在表里、内容要到设备上才知道、语法拆不明白
        ('W', """
            /data/local/tmp/ls
            some-new-tool --help
            $CMD tap 1 2
            sh -c "$CMD"
            sh /sdcard/a.sh
            eval ls
            su
            sh
            run-as com.example.game
            echo 'unclosed
            echo "unclosed
            echo $(ls
            cat <<EOF
            case x in x) ls;; esac
            f() { ls; }
            [[ a > b ]]
            LS /sdcard
            """),
    };

    static readonly (string Service, AccessClass Want, string Label)[] Labels =
    {
        ("shell:ls; input tap 1 2", AccessClass.ForegroundWrite, "操作屏幕"),
        ("shell:cat /a > /sdcard/b", AccessClass.ForegroundWrite, "写文件"),
        ("shell:cd /sdcard && ls", AccessClass.ReadOnly, "查文件"),
        ("shell:su -c 'dd if=/proc/12/mem bs=1 count=1' | head -c 1", AccessClass.ReadOnly, "读内存中"),
        ("shell:uiautomator dump /sdcard/a.xml", AccessClass.ReadOnly, "读取界面"),
        ("shell:rm -f /data/local/tmp/codex-ui.xml; uiautomator dump --compressed /data/local/tmp/codex-ui.xml; true", AccessClass.ReadOnly, "读取界面"),
        ("shell:rm -f /sdcard/a", AccessClass.ForegroundWrite, "修改文件/设置"),
        ("shell:logcat -c", AccessClass.ForegroundWrite, "清理/设置日志"),
        ("exec:cmd package 'install' -S 1234", AccessClass.ForegroundWrite, "安装应用"),
        ("shell:am force-stop com.example.game", AccessClass.ForegroundWrite, "强停应用"),
        ("shell:some-new-tool", AccessClass.ForegroundWrite, "执行命令"),
        ("shell:", AccessClass.ForegroundWrite, "交互 shell"),
        ("shell:ls\ninput tap 1 2", AccessClass.ForegroundWrite, "操作屏幕"),
        ("shell:ls /a\nls /b", AccessClass.ReadOnly, "查文件"),
        // 回车不是空白也不是换行：后面的 # 不是注释，后面的命令照样执行
        ("shell:ls \r#; input tap 1 2", AccessClass.ForegroundWrite, "操作屏幕"),
        ("shell:echo \"$\\\n(input tap 1 2)\"", AccessClass.ForegroundWrite, "操作屏幕"),
        ("shell:sed 'a\\\ny/\nw /sdcard/x\n//p' /sdcard/a", AccessClass.ForegroundWrite, "执行命令"),
        ("shell:su 0 sh -c 'cat /proc/$(pidof x)/maps'", AccessClass.ReadOnly, "读内存中"),
        ("abb_exec:package\0list\0packages", AccessClass.ReadOnly, "查询应用"),
        ("abb_exec:package\0path\0com.example.game", AccessClass.ReadOnly, "查询应用"),
        ("abb_exec:package\0install\0-S\01234", AccessClass.ForegroundWrite, "安装/管理应用"),
        ("host-transport-id:3:get-state", AccessClass.ReadOnly, "查询状态"),
        ("host-transport-id:3:forward:tcp:1;tcp:2", AccessClass.ReadOnly, "端口转发"),
    };

    public static void Run(Action<string, Action> test)
    {
        test("命令分类：按语法拆开逐段查表，一行一种写法", () =>
        {
            var wrong = new List<string>();
            foreach (var (want, commands) in Cases)
                foreach (string command in commands.Split('\n').Select(c => c.Trim('\r')).Where(c => c.Length > 0))
                {
                    char got = AdbProtocol.Classify("shell:" + command).Access == AccessClass.ReadOnly ? 'R' : 'W';
                    if (got != want) wrong.Add($"{command}  应为 {want}，得到 {got}");
                }
            if (wrong.Count > 0) throw new Exception("\n  " + string.Join("\n  ", wrong));
        });

        test("命令分类：很长、套得很深的命令不会卡住或撑爆，看不懂的按写入", () =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            foreach (var (open, close) in new[] { ("${", "}"), ("\"${", "}\""), ("$(", ")"), ("\"$(", ")\""), ("$((", "))"), ("(", ")"), ("`", "`") })
                foreach (string tail in new[] { "", string.Concat(Enumerable.Repeat(close, 20000)) })
                    if (AdbProtocol.Classify("shell:echo " + string.Concat(Enumerable.Repeat(open, 20000)) + tail).Access == AccessClass.ReadOnly && open != "`")
                        throw new Exception(open + " 套两万层应按写入");
            foreach (string many in new[] { "dd ", "print ", "a|", "ls;", "'x' ", "w " })
                AdbProtocol.Classify("shell:awk '" + string.Concat(Enumerable.Repeat(many, 20000)) + "' " + string.Concat(Enumerable.Repeat(many, 20000)));
            if (watch.Elapsed.TotalSeconds > 5) throw new Exception($"太慢：{watch.Elapsed.TotalSeconds:0.0} 秒");
        });

        test("命令分类：整条的说法取自起决定作用的那一段", () =>
        {
            foreach (var (service, want, label) in Labels)
            {
                var got = AdbProtocol.Classify(service);
                if (got != (want, label)) throw new Exception($"{service} 应为 {want}/{label}，得到 {got}");
            }
        });

        test("认得出各种指定设备的写法", () =>
        {
            foreach (var (service, want) in new (string, AdbTarget?)[]
            {
                ("host:transport:127.0.0.2:5555", new(TargetKind.Serial, "127.0.0.2:5555", null)),
                ("host:tport:serial:emulator-5554", new(TargetKind.Serial, "emulator-5554", null)),
                ("host:transport-id:12", new(TargetKind.Id, "12", null)),
                ("host:tport:any", new(TargetKind.Any, null, null)),
                ("host:transport-usb", new(TargetKind.Usb, null, null)),
                ("host-serial:127.0.0.2:5555:get-state", new(TargetKind.Serial, "127.0.0.2:5555", "get-state")),
                ("host-transport-id:12:forward:tcp:1;tcp:2", new(TargetKind.Id, "12", "forward:tcp:1;tcp:2")),
                ("host-local:get-state", new(TargetKind.Local, null, "get-state")),
                ("host:forward:tcp:1;tcp:2", new(TargetKind.Any, null, "forward:tcp:1;tcp:2")),
                ("host:devices-l", null), ("host:version", null), ("shell:ls", null),
            })
                if ((AdbTarget.TryParse(service, out var got) ? got : (AdbTarget?)null) != want)
                    throw new Exception($"{service} 应为 {want}，得到 {got}");
            foreach (var (service, want) in new[]
            {
                ("tcp:27042", "tcp:27042"), ("localabstract:frida", "localabstract:frida"),
                ("host-serial:127.0.0.2:5555:forward:norebind:tcp:7777;localabstract:x", "端口转发 tcp:7777 → localabstract:x"),
                ("reverse:forward:tcp:1;tcp:2", "反向转发 tcp:1 → tcp:2"),
                ("reverse:list-forward", null), ("host-serial:a:killforward:tcp:1", null), ("shell:ls", null), ("sync:", null),
            })
                if (AdbProtocol.ChannelOf(service) != want) throw new Exception($"{service} 的通道应为 {want}，得到 {AdbProtocol.ChannelOf(service)}");
        });
    }
}
