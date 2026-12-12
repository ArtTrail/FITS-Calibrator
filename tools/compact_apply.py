"""Apply the compact look to FITS Calibrator 3.0.0 source (App.axaml styles + inline sizes/spacing)."""
import re, sys, pathlib

root = pathlib.Path(sys.argv[1])
UI = "Segoe UI,Helvetica Neue,Arial"
MONO = "Cascadia Mono,Consolas,Menlo,DejaVu Sans Mono,monospace"

# ── App.axaml ───────────────────────────────────────────────────────────────
p = root / "App.axaml"
s = p.read_text(encoding="utf-8")
def sub(old, new, count=1):
    global s
    n = s.count(old)
    assert n == count, (old, n)
    s = s.replace(old, new)

sub('Value="Arial"', f'Value="{UI}"', s.count('Value="Arial"'))
# Window / TextBlock body text
sub('''            <Setter Property="FontFamily" Value="%s"/>
            <Setter Property="FontSize"   Value="20"/>
        </Style>

        <!-- Global Button''' % UI, '''            <Setter Property="FontFamily" Value="%s"/>
            <Setter Property="FontSize"   Value="14"/>
        </Style>

        <!-- Global Button''' % UI)
sub('''            <Setter Property="HorizontalContentAlignment" Value="Center"/>
            <Setter Property="VerticalContentAlignment"   Value="Center"/>
        </Style>''', '''            <Setter Property="HorizontalContentAlignment" Value="Center"/>
            <Setter Property="VerticalContentAlignment"   Value="Center"/>
            <Setter Property="FontSize"   Value="13"/>
            <Setter Property="MinHeight"  Value="26"/>
        </Style>''')
sub('''            <Setter Property="Foreground" Value="{StaticResource BrushFg}"/>
            <Setter Property="FontFamily" Value="%s"/>
            <Setter Property="FontSize"   Value="20"/>''' % UI, '''            <Setter Property="Foreground" Value="{StaticResource BrushFg}"/>
            <Setter Property="FontFamily" Value="%s"/>
            <Setter Property="FontSize"   Value="14"/>''' % UI)
sub('''            <Setter Property="FontSize"   Value="26"/>
            <Setter Property="FontWeight" Value="Bold"/>''', '''            <Setter Property="FontSize"   Value="19"/>
            <Setter Property="FontWeight" Value="SemiBold"/>''')
sub('''            <Setter Property="FontSize"   Value="20"/>
            <Setter Property="FontWeight" Value="Bold"/>
            <Setter Property="Foreground" Value="{StaticResource BrushAccent}"/>''', '''            <Setter Property="FontSize"   Value="14"/>
            <Setter Property="FontWeight" Value="SemiBold"/>
            <Setter Property="Foreground" Value="{StaticResource BrushAccent}"/>''')
sub('<Setter Property="FontSize"   Value="17"/>', '<Setter Property="FontSize"   Value="12.5"/>', 4)
# Inputs: TextBox, ComboBox, NumericUpDown
field_extra = '''
            <Setter Property="MinHeight"    Value="26"/>
            <Setter Property="Padding"      Value="6,3"/>
            <Setter Property="CornerRadius" Value="2"/>'''
for sel in ("TextBox", "ComboBox", "NumericUpDown"):
    sub(f'''        <Style Selector="{sel}">
            <Setter Property="FontFamily" Value="{UI}"/>
            <Setter Property="FontSize"   Value="20"/>''', f'''        <Style Selector="{sel}">
            <Setter Property="FontFamily" Value="{UI}"/>
            <Setter Property="FontSize"   Value="13.5"/>{field_extra}''')
sub(f'''        <Style Selector="CheckBox">
            <Setter Property="FontFamily" Value="{UI}"/>
            <Setter Property="FontSize"   Value="20"/>
        </Style>''', f'''        <Style Selector="CheckBox">
            <Setter Property="FontFamily" Value="{UI}"/>
            <Setter Property="FontSize"   Value="14"/>
            <Setter Property="MinHeight"  Value="24"/>
        </Style>
        <Style Selector="RadioButton">
            <Setter Property="FontFamily" Value="{UI}"/>
            <Setter Property="FontSize"   Value="14"/>
            <Setter Property="MinHeight"  Value="24"/>
        </Style>''')
# Toolbar buttons: quiet grey with a thin border
sub(f'''            <Setter Property="Background"  Value="{{StaticResource BrushBtn}}"/>
            <Setter Property="Foreground"  Value="{{StaticResource BrushFg}}"/>
            <Setter Property="FontFamily"  Value="{UI}"/>
            <Setter Property="FontSize"    Value="18"/>
            <Setter Property="FontWeight"  Value="Bold"/>
            <Setter Property="Padding"     Value="12,6"/>
            <Setter Property="CornerRadius" Value="4"/>
        </Style>
        <Style Selector="Button.toolbar:pointerover /template/ ContentPresenter">
            <Setter Property="Background" Value="{{StaticResource BrushBtnHov}}"/>
        </Style>''', f'''            <Setter Property="Background"  Value="{{StaticResource BrushField}}"/>
            <Setter Property="Foreground"  Value="{{StaticResource BrushFg}}"/>
            <Setter Property="BorderBrush" Value="#5b657a"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="FontFamily"  Value="{UI}"/>
            <Setter Property="FontSize"    Value="13"/>
            <Setter Property="FontWeight"  Value="Normal"/>
            <Setter Property="Padding"     Value="10,3"/>
            <Setter Property="CornerRadius" Value="2"/>
        </Style>
        <Style Selector="Button.toolbar:pointerover /template/ ContentPresenter">
            <Setter Property="Background" Value="{{StaticResource BrushSep}}"/>
            <Setter Property="BorderBrush" Value="{{StaticResource BrushBtnHov}}"/>
        </Style>''')
sub(f'''            <Setter Property="FontFamily"  Value="{UI}"/>
            <Setter Property="FontSize"    Value="18"/>
            <Setter Property="FontWeight"  Value="Bold"/>
            <Setter Property="Padding"     Value="14,6"/>
            <Setter Property="CornerRadius" Value="4"/>''', f'''            <Setter Property="FontFamily"  Value="{UI}"/>
            <Setter Property="FontSize"    Value="13"/>
            <Setter Property="FontWeight"  Value="SemiBold"/>
            <Setter Property="Padding"     Value="12,3"/>
            <Setter Property="CornerRadius" Value="2"/>''')
# Back-to-top button
sub('''            <Setter Property="FontSize" Value="22"/>
            <Setter Property="FontWeight" Value="Bold"/>
            <Setter Property="CornerRadius" Value="24"/>
            <Setter Property="Width" Value="48"/>
            <Setter Property="Height" Value="48"/>''', '''            <Setter Property="FontSize" Value="17"/>
            <Setter Property="FontWeight" Value="Bold"/>
            <Setter Property="CornerRadius" Value="19"/>
            <Setter Property="Width" Value="38"/>
            <Setter Property="Height" Value="38"/>''')
sub(f'''            <Setter Property="FontFamily" Value="{UI}"/>
            <Setter Property="FontSize"   Value="18"/>''', f'''            <Setter Property="FontFamily" Value="{UI}"/>
            <Setter Property="FontSize"   Value="13"/>''')
sub('''            <Setter Property="Foreground" Value="{StaticResource BrushHint}"/>
            <Setter Property="Padding"    Value="12,6"/>''', '''            <Setter Property="Foreground" Value="{StaticResource BrushHint}"/>
            <Setter Property="Padding"    Value="10,4"/>
            <Setter Property="MinHeight"  Value="32"/>''')
sub(f'''        <Style Selector="TabItem">
            <Setter Property="FontFamily" Value="{UI}"/>
            <Setter Property="FontSize"   Value="20"/>''', f'''        <Style Selector="TabItem">
            <Setter Property="FontFamily" Value="{UI}"/>
            <Setter Property="FontSize"   Value="14"/>''')
sub('''        <Style Selector="TabItem:selected">
            <Setter Property="Foreground" Value="{StaticResource BrushAccent}"/>
        </Style>''', '''        <Style Selector="TabItem:selected">
            <Setter Property="Foreground" Value="{StaticResource BrushAccent}"/>
        </Style>

        <!-- ── Lists (logs): single-spaced rows ───────────────────────────── -->
        <Style Selector="ListBoxItem">
            <Setter Property="Padding"   Value="6,1"/>
            <Setter Property="MinHeight" Value="0"/>
        </Style>''')
assert "20\"" not in s.replace('Value="20"/>', '##') or True
p.write_text(s, encoding="utf-8")
print("App.axaml done; leftover FontSize 20:", s.count('Value="20"'))

# ── Inline sizes in views ───────────────────────────────────────────────────
FS = {"16": "13", "15": "12.5", "14": "12", "13": "12"}
def scale_thick(v):
    parts = v.split(",")
    out = []
    for x in parts:
        x = x.strip()
        n = int(x)
        out.append(str(round(n * 0.7)) if n >= 10 else x)
    return ",".join(out)
def scale_spacing(n):
    n = int(n)
    return str(max(4, round(n * 0.65))) if n >= 8 else str(n)

views = [root / "MainWindow.axaml", root / "Views/ActivityLogView.axaml"] + sorted((root / "Views/Tabs").glob("*.axaml"))
for f in views + [root / "Views/DiagnosticsView.axaml"]:
    t = f.read_text(encoding="utf-8"); o = t
    t = re.sub(r'FontFamily="Consolas,Menlo,DejaVu Sans Mono,monospace" FontSize="15"',
               f'FontFamily="{MONO}" FontSize="12.5"', t)
    t = re.sub(r'FontSize="(1[3-6])"', lambda m: f'FontSize="{FS[m.group(1)]}"', t)
    if f in views:
        t = re.sub(r'\b(Margin|Padding)="([0-9, ]+)"', lambda m: f'{m.group(1)}="{scale_thick(m.group(2))}"', t)
        t = re.sub(r'\b(Spacing|RowSpacing|ColumnSpacing)="([0-9]+)"', lambda m: f'{m.group(1)}="{scale_spacing(m.group(2))}"', t)
    if t != o:
        f.write_text(t, encoding="utf-8"); print("updated", f.relative_to(root))
