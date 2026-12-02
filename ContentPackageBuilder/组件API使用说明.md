# TLFirearmComponent 组件 API 使用说明

`<TLFirearmComponent>` 写在武器的 `<Item>` 下，与 `<RangedWeapon>` 和枪身的 `<ItemContainer>` 同级。它选择发射路径、指定弹匣槽，并可选配换匣、枪机和抛壳动画。本文覆盖插件专用属性、旧写法以及枪机图层用到的原版 Sprite 属性。

小数用点号，如 `0.38`。坐标用逗号分隔，如 `"-1,-6"`。向量的坐标原点和单位取决于属性，见下表。

## 1. `<TLFirearmComponent>`

| 属性 | 值 | 默认值 | 作用 |
| --- | --- | --- | --- |
| `magazinecontainerindex` | 从 `0` 起的整数 | `0` | 选出武器上的弹匣容器。按武器上 `ItemContainer` 的配置顺序编号，其他组件不占编号。 |
| `magazineslot` | 从 `0` 起的整数，须小于该容器的容量 | `0` | 选出上述容器内实际放弹匣的格子。容量为 `1` 时使用 `0`。 |
| `firingpath` | `PerShotSync` 或 `Native` | `PerShotSync` | `PerShotSync` 由插件处理逐发请求，由服务端或单机结算，从模组弹匣取出匣顶弹发射。 `Native` 使用原版 `RangedWeapon.Use`，模组混装弹匣通过自身的隐藏供弹槽给原版提供当前匣顶弹。省略或填写未定义的值会回到默认路径。 |

容器和格子索引指向的是**枪上存放整个弹匣的格子**。弹匣内部存放待发弹丸的隐藏槽由弹匣配置。容器不存在、索引为负或格子越界时，插件无法定位弹匣槽。容器有效但格子为空时，可以通过换匣流程装入新匣。

两条路径均配合武器的 `<RangedWeapon>` 使用。`RangedWeapon.reload` 以秒为单位，控制两次开火之间的冷却。`holdtrigger="true"` 用于原版路径的按住扳机连发。使用混装弹匣的原版路径时，将弹匣的 `TLMagazineComponent.nativefeed` 设为 `true`，提供容量为 `1` 的隐藏供弹槽，并让槽的 `<Containable>` 接收散弹堆 `TLAmmoStackComponent.projectile` 指向的弹丸。应移除会向同一供弹格自动生成固定弹种的原版 `<Use />` 配置。

## 2. `<ReloadAnimation>`

可选，直接写在武器的 `<TLFirearmComponent>` 下。开启后，装备着枪时，从角色物品栏拖入新匣，或将枪上旧匣拖到可用的普通物品栏格，可以触发对应动作。枪上弹匣容器须允许拖放并接受该弹匣。有旧匣时，替换动作需要一个能收下旧匣的空普通格。

### 开关和时长

| 属性 | 值 | 默认值 | 作用 |
| --- | --- | --- | --- |
| `enabled` | `true` / `false` | `true` | 启用插件的换匣流程。写 `false` 关闭。省略整个节点时，根据旧版根属性决定是否启用，无旧设置时关闭。 |
| `verticalpath` | `true` / `false` | `false` | 改变 `carry` 和 `align` 的原点和轴向，详见坐标说明。为 `true` 时，新匣还会在持匣点短暂停留，停留已计入 `insertseconds`。 |
| `reachseconds` | `0.10`–`5.00` 秒 | `0.20` | 空手从 `rest` 伸到旧匣处抓匣，或伸到新匣的取匣点。 |
| `stowseconds` | `0.10`–`5.00` 秒 | `0.32` | 旧匣从 `seat` 经 `align` 移到 `carry`，完成拔匣后的收手动作。 |
| `insertseconds` | `0.25`–`5.00` 秒 | `0.70` | 新匣从 `carry` 经 `align` 移到 `seat`，到位时尝试将真实的弹匣放入枪槽。 |

有限数值超出范围时会被限制到表中的上下限。无法解析的数值和非有限数值使用默认值。空枪装入用 `reachseconds + insertseconds`，拔出旧匣用 `reachseconds + stowseconds`，有旧匣时替换用三段之和。拔匣和插匣音效可继续配在枪上弹匣容器的 `<Containable>` 中，以 `StatusEffect type="OnRemoved"` 和 `type="OnInserted"` 随实际库存转移触发。

### 持枪姿势和路径

位置格式均为 `"X,Y"`，使用游戏显示单位，直接填写游戏中所需的偏移量。换匣代码不会把这些位置再乘武器 `scale`。枪身局部坐标下，以朝右的武器为基准，`+X` 朝枪口，`+Y` 朝上，偏移随枪朝向镜像、随枪身旋转。

| 属性 | 值 | 默认值 | 作用 |
| --- | --- | --- | --- |
| `holdpos` | 肩部相对偏移 `"X,Y"` | 沿用原版姿势 | 有效的非零值指定换匣期间枪相对肩部的位置。省略、填 `"0,0"` 或填无效值时沿用原版持枪姿势。平时仍用 `Holdable` 的配置。 |
| `holdangle` | 角度，单位为度，可用正负小数 | `0` | 换匣时传给原版持枪接口的角度。配置了有效的非零 `holdpos` 才会使用它。 |
| `rest` | 枪身局部偏移 `"X,Y"` | `"1,5"` | 左手开始伸手前的位置，原点是枪身中心。 |
| `carry` | 路径点 `"X,Y"` | `"-16,-24"` | 拔匣后的持匣点，也是取到新匣后开始上推的位置。数值主要决定弹匣离枪的距离。 |
| `align` | 路径点 `"X,Y"` | `"-1,-18"` | 对准匣口的中间点，最终从这里把弹匣推到 `seat`。 |
| `seat` | 枪身局部偏移 `"X,Y"` | `"-1,-6"` | 弹匣到位时的中心，原点是枪身中心。应与对应枪槽的 `<Containable itempos="…">` 一致，以免动画结束时贴图跳位。 |
| `grip` | 相对弹匣中心的偏移 `"X,Y"` | `"0,-5"` | 左手抓住弹匣的位置，偏移随枪朝向镜像、随枪身旋转。通常将 `Y` 调得更负会把手的目标移向匣底。 |

- `verticalpath="false"` 时，`carry`、`align` 从枪身中心量起，并随枪身一起旋转。武器倾斜时，轨迹也会跟着倾斜。
- `verticalpath="true"` 时，`carry`、`align` 从**已旋转到实际位置的 `seat`** 量起。位移沿世界轴，`X` 随角色朝向镜像，`Y` 始终沿世界竖直方向。用 `carry="0,-54" align="0,-18"` 可以让弹匣从匣口正下方 54 个单位开始竖直推入。`rest`、`seat`、`grip` 仍按上表解释。

调整时先让 `seat` 与原版匣口对齐，再设置 `carry` 的距离、`align` 的过渡点和 `grip` 的手部贴合位置。

### 旧版根属性

有 `<ReloadAnimation>` 时，整组参数从子节点读取，子节点省略的属性使用表中默认值。没有子节点时，根节点仍接受旧版属性。

| 旧版根属性 | 对应子节点属性 |
| --- | --- |
| `reloadanimation`，默认 `false` | `enabled`，子节点内默认 `true` |
| `reloadverticalpath` | `verticalpath` |
| `reloadreachseconds` | `reachseconds` |
| `reloadstowseconds` | `stowseconds` |
| `reloadinsertseconds` | `insertseconds` |
| `reloadholdpos` | `holdpos` |
| `reloadholdangle` | `holdangle` |
| `reloadrest` | `rest` |
| `reloadcarry` | `carry` |
| `reloadalign` | `align` |
| `reloadseat` | `seat` |
| `reloadgrip` | `grip` |

## 3. `<BoltAnimation>`

可选，直接写在武器的 `<TLFirearmComponent>` 下。它配置客户端看到的枪机和弹壳表现，两条发射路径均可使用。配置启用后，枪机在前位时也会绘制 `MovingSprite`，有遮挡图时按枪身底图、枪机、遮挡图的顺序绘制。

| 属性 | 值 | 默认值 | 作用 |
| --- | --- | --- | --- |
| `travel` | 大于 `0` 的有限小数，单位为原始贴图像素 | `0` | 枪机沿枪身局部 `-X` 向枪尾移动的最大距离。实际位移为 `travel × 武器 scale`。例如 `travel="130"`、`scale="0.08"`，最大位移为 10.4 个游戏显示单位。 |

缺少 `<BoltAnimation>`、`travel` 未通过检查，或缺少可解析的 `<MovingSprite>`，都会关闭此组表现。旧版根节点上残留的 `bolttravel`、`boltspriteindex` 和 `caseejectpos` 对当前枪机与抛壳绘制均不生效。迁移时用这一组节点指定贴图、位移和抛壳点。

### `<MovingSprite>` 和 `<CoverSprite>`

两者直接写在 `<BoltAnimation>` 下并共用同一组属性。`<MovingSprite>` 是必需的枪机图层，开火时从前位后移再复位。`<CoverSprite>` 是可省略的固定遮挡层。

| 属性 | 值 | 默认值 | 作用 |
| --- | --- | --- | --- |
| `texture` | 非空的纹理路径 | 必填 | 使用 `%ModDir%/Content/…` 指向本模组贴图，或使用 `Content/…` 指向原版贴图。 |
| `sourcerect` | `"X,Y,宽,高"`，通常用整数像素 | 整张纹理 | 从 PNG 的左上角开始裁图，`+X` 向右，`+Y` 向下。宽高应为正，裁切区域应在图片内。 |
| `origin` | `"X,Y"`，通常使用 `0`–`1` 的比例 | `"0.5,0.5"` | 裁切区域内的锚点。`"0,0"` 为左上角，`"0.5,0.5"` 为中心，`"1,1"` 为右下角。 |
| `position` | 有限坐标 `"X,Y"`，单位为原始贴图像素 | `"0,0"` | 从武器的绘制原点到此图层锚点的偏移。枪身局部 `+X` 朝枪口，`+Y` 朝上。偏移会乘武器 `scale` 并跟随枪身镜像、旋转。对枪机层而言，这里设定的是前位。 |
| `sheetindex` | 图集格子 `"列,行"`，从 `0` 起 | 省略时按 `sourcerect` 裁切 | 原版 Sprite 的等尺寸图集写法。填写时会用 `sheetindex` 和 `sheetelementsize` 计算裁切区域。 |
| `sheetelementsize` | `"宽,高"`，正整数像素 | `"0,0"` | 每格的尺寸，与 `sheetindex` 配套填写。 |
| `compress` | `true` / `false` | `true` | 原版 Sprite 的纹理加载压缩选项。 |
| `name` | 字符串 | 无 | 原版 Sprite 的名字元数据。枪机组件按节点名读取图层，填这个属性不会改变图层用途。 |
| `size` | `"X,Y"` 比例 | `"1,1"` | 原版 Sprite 会读入该属性。枪机和遮挡图层的实际绘制缩放由武器 `scale` 决定。 |
| `depth` | 小数 | `0.001` | 原版 Sprite 会读入该属性。枪机组件以底图深度为基准固定叠放两个图层。 |

原版 Sprite 也允许在图层下写 `<Override language="语言标识">`。客户端语言匹配时，可以通过其 `texture`、`sourcerect` 或成对的 `sheetindex` 和 `sheetelementsize` 替换图源或裁切。图层本身仍须有非空 `texture`。

制作分层图时，可以让底图、枪机图和遮挡图采用同一画布、裁切范围和 `origin`，两个图层都写 `position="0,0"`。图层采用紧裁切时，通过 `origin` 和 `position` 将其前位对回底图。

### `<CaseEjection>`

可选，直接写在 `<BoltAnimation>` 下。枪机到达最大后移位置时，客户端从配置点生成游戏的 `casingfirearm` 粒子。弹壳的贴图、抛出速度和枪机动作时长没有此组件的 XML 参数。

| 属性 | 值 | 默认值 | 作用 |
| --- | --- | --- | --- |
| `position` | 有限坐标 `"X,Y"`，单位为原始贴图像素 | 省略时不抛壳 | 抛壳点相对枪身原点的偏移，`+X` 朝枪口，`+Y` 朝上。偏移乘武器 `scale`，跟随枪体方向和旋转，从固定抛壳口飞出。`"0,0"` 表示从枪身原点抛出。 |

## 4. AK101 连发现有配置

下例可放在同款 AK101 的 `<Item>` 中。武器的底图、持握、`RangedWeapon` 和弹匣容器仍写在同一 `<Item>` 中。此例对应 `scale="0.08"`、`RangedWeapon reload="0.135"` 和弹匣容器的 `Containable itempos="-1,-6"`。

```xml
<TLFirearmComponent magazinecontainerindex="0" magazineslot="0" firingpath="Native">
  <ReloadAnimation verticalpath="true"
                   holdpos="50,-5" holdangle="-30"
                   reachseconds="0.38" stowseconds="0.3" insertseconds="0.8"
                   rest="1,5" carry="-15,-54" align="0,-18"
                   seat="-1,-6" grip="0,-5" />
  <BoltAnimation travel="130">
    <MovingSprite texture="%ModDir%/Content/Items/Weapons/Guns/FL/AK101_B.png"
                  sourcerect="4,0,1886,406" origin="0.5,0.5" position="0,0" />
    <CoverSprite texture="%ModDir%/Content/Items/Weapons/Guns/FL/AK101_C.png"
                 sourcerect="4,0,1886,406" origin="0.5,0.5" position="0,0" />
    <CaseEjection position="-6,126" />
  </BoltAnimation>
</TLFirearmComponent>
```

当前实现见 [TLFirearmComponent.cs](../SharedProject/SharedSource/Weapons/TLFirearmComponent.cs)、[TLFirearmReloadSettings.cs](../SharedProject/SharedSource/Weapons/TLFirearmReloadSettings.cs)、[TLFirearmBoltSettings.cs](../ClientProject/ClientSource/Weapons/TLFirearmBoltSettings.cs) 和 [AK101 XML](Content/Items/Weapons/Guns/Bullets.xml)。
