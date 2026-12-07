using Terraria;

namespace AiTerra
{
    // 寻路总入口。盖房、开箱、狩猎、/nav_recede 都从这里发寻路、看结果,真正走路的是 nav2(NavRunner)。
    // 这一层只管四件事:
    //   1. 远路先交给 PylonRoute 比一比坐晶塔/回城/传队友划不划算;
    //   2. 把调用方的目标语义(Mode)换成 nav2 的目标;
    //   3. 氧气保护接管时把这一趟挂起,换完气接着走;
    //   4. 结束时记下结果(LastStop/LastDetail)并推一条 nav_done 事件。
    // 名字是历史遗留(12-04 以前这里还有一套"滚动窗口"旧规划器),调用点太多,不改名。
    public static class RecedingNav
    {
        // 目标语义:
        //   Snap     点在半空就落到下面的地面,站上去算到。不带模式时的默认
        //   Mine     目标格挖空算到(矿埋在石头里,人站不进去)
        //   Stand    不落地,脚踩准那一格才算到(房址)
        //   Reach    够得着就算到(悬空的东西,站不上去也放不了块)
        //   Near     /nav_recede 不带模式:给的行可能是头顶也可能是地板,按附近能站的行算
        //   Surface  走地表(nav2 自己分段)
        //   Interact 够得着并且能右键(箱子、NPC)
        //   Pickup   走到 2 格以内能站的地方(捡掉落物,掉在家具上时站不进那一格)
        public enum Mode { Snap, Mine, Stand, Reach, Near, Surface, Interact, Pickup }

        // 坐塔/回城/传队友那段也算在跑:守护、交易这些调用方等的是整趟
        static bool _running;
        public static bool Active { get => _running || PylonRoute.IsRunning; set => _running = value; }
        // 只看自己这趟(PylonTravel 自己用)
        public static bool ActiveSelf => _running;
        // 上一趟怎么结束的:跑着或没跑过是 null;done / stopped / oxygen / died / nav2 的失败原因
        public static string LastStop;
        public static string LastDetail = "";
        // Halt.All 在给氧气保护清场时为真:这期间的 Stop 只是顺手清一下,挂起的这趟别丢
        public static bool Halting;

        // 现在在去哪(nav2 解析目标后会回填真正的落脚格)
        static int _goalX, _goalY;
        public static int GoalWx => _goalX;
        public static int GoalWy => _goalY;
        // 调用方原样给的坐标(Snap 改写之前)。坐塔那段报原目标,守护靠它认"是不是我发的"
        static int _askX, _askY;
        public static int RequestedWx => PylonRoute.IsRunning ? PylonRoute.GoalX : _askX;
        public static int RequestedWy => PylonRoute.IsRunning ? PylonRoute.GoalY : _askY;

        // 这一趟的参数,换完气重发时原样带上
        static Mode _mode;
        static int _boost, _digCap;
        static bool _keepAfterRescue, _wet, _noMine, _noBuild, _noPlace, _corridor = true;
        static Nav.Game.DigGuard _guard;

        static int _job;       // 正在跑的 nav2 任务号,0 = 没有
        static int _airJob;    // 氧气保护叫的"上岸换气"任务号

        // 氧气保护:挂起中、本趟被救了几次、最近一次被救时离目标还有多远
        static bool _paused;
        static int _saves, _closest, _recallsAtPause;
        const int MaxSaves = 3;
        // 比上次被救时近了这么多格就不算白救,次数重数(穿脚蹼上浮快,每次都能往前挖一段)
        const int SaveProgress = 5;
        const int AirSearchRadius = 60;

        // 老调用点的简写:exact=true 是挖到那一格,否则落地后站上去
        public static void Start(int goalWx, int goalWy, bool exact = false)
        {
            var mode = Mode.Snap;
            if (exact) mode = Mode.Mine;
            Start(goalWx, goalWy, mode, rangeBoost: 0);
        }

        // rangeBoost:到了要用工具时补的手长。resumable:调用方自己在等结果(tb_nav),氧气保护救完接着走;
        //   编排层被 Halt 停了就没人要这趟了,所以默认不接。ignoreWater:这趟就是要下水(/dive)。
        // noMine 绝不挖;noBuild 不挖不搭;noPlace 能挖但不放块不放绳(捡掉落);corridor 远路先算粗走廊。
        // digGuard/digCap 只给地下狩猎:禁挖区和最多挖几格。带禁挖区的不坐晶塔
        public static void Start(int goalWx, int goalWy, Mode mode, int rangeBoost = 0, bool resumable = false, bool ignoreWater = false, bool noMine = false, bool noBuild = false, bool corridor = true, bool noPlace = false,
            Nav.Game.DigGuard digGuard = null, int digCap = 0)
        {
            // 远路先比坐塔。PylonRoute 自己那几段(走去塔、举镜子)不拦;调用方每帧拿同一个目标来调也不重比
            bool repeatCall = _running && !PylonRoute.IsRunning && _askX == goalWx && _askY == goalWy;
            if (digGuard == null && !PylonRoute.InternalLeg && !repeatCall)
            {
                bool sameRoute = PylonRoute.IsRunning && PylonRoute.GoalX == goalWx && PylonRoute.GoalY == goalWy;
                if (PylonRoute.Intercept(goalWx, goalWy, mode, rangeBoost, ignoreWater, noMine, noBuild, corridor, noPlace, resumable))
                {
                    if (!sameRoute && _running && !PylonRoute.InternalLeg) StopSelf();
                    return;
                }
                if (PylonRoute.IsRunning) PylonRoute.Stop("新的寻路目标");
            }

            noBuild |= NavRules.PreserveTerrain;
            // 撒旦军队期间水晶周围原版不让挖不让放
            if (Dd2.ForcesNoBuild(goalWx, goalWy)) { noMine = true; noBuild = true; }

            bool sameRules = _noMine == noMine && _noBuild == noBuild && _noPlace == noPlace && ReferenceEquals(_guard, digGuard) && _digCap == digCap;
            bool sameSurface = _running && mode == Mode.Surface && _mode == mode && _askX == goalWx && _askY == goalWy;
            _askX = goalWx; _askY = goalWy;
            _keepAfterRescue = resumable; _wet = ignoreWater; _corridor = corridor;
            _noMine = noMine; _noBuild = noBuild; _noPlace = noPlace; _guard = digGuard; _digCap = digCap;

            // 先落地再比"是不是同一个目标":存下来的是落地后的行
            if (mode == Mode.Snap) goalWy = NavRules.SnapGoal(goalWx, goalWy);
            // 同一个目标已经在跑:别重发(调用方每帧调的话 nav2 永远在重新规划,人一步不动)
            if (_running && (sameSurface || (_goalX == goalWx && _goalY == goalWy && _mode == mode)) && sameRules) return;

            _saves = 0;
            _closest = int.MaxValue;
            // 人正在上浮换气,这时开工两边抢身体:记下目标,换完气走这个
            if (_paused || OxygenRescue.Active) PauseWith(goalWx, goalWy, mode, rangeBoost);
            else Dispatch(goalWx, goalWy, mode, rangeBoost);
        }

        static void Dispatch(int gx, int gy, Mode mode, int boost)
        {
            var at = new Nav.Core.TilePos(gx, gy);
            Nav.Core.NavGoal goal = mode switch
            {
                Mode.Mine => new Nav.Core.MineTile(at),
                Mode.Reach => new Nav.Core.ReachTile(at),
                Mode.Interact => new Nav.Core.ReachTile(at, Interaction: true),
                Mode.Pickup => new Nav.Core.NearestStand(at, 2),
                _ => new Nav.Core.StandAt(at)
            };
            // 先占号再发:规划失败的回调可能比这里往下走得还快
            int id = Nav.Game.NavRunner.ReserveId();
            _job = id;
            _mode = mode; _goalX = gx; _goalY = gy; _boost = boost;
            LastStop = null; LastDetail = ""; _running = true;
            Nav.Game.NavRunner.MarkTravel(id);
            Nav.Game.NavRunner.Go(id, goal, mode == Mode.Near, boost, _wet, noDig: _noBuild, noMine: _noMine, surface: mode == Mode.Surface,
                corridor: _corridor, noPlace: _noPlace, guard: _guard, digCap: _digCap);
        }

        // nav2 把目标落到了具体哪一格
        public static void Nav2GoalResolved(int job, int x, int y)
        {
            if (job == _job) { _goalX = x; _goalY = y; }
        }

        // nav2 一趟结束:到了 = done,取消 = stopped,失败原样报它的原因
        public static void Nav2Finished(int job, string state, string reason, string detail, int goalX, int goalY)
        {
            if (job == _airJob)
            {
                _airJob = 0;
                DiagLog.Write($"[nav] 上岸换气结束 {state} {reason} {detail}");
                return;
            }
            if (job != _job) return;
            _job = 0;
            _goalX = goalX; _goalY = goalY;
            LastDetail = detail ?? "";
            Finish(state == "arrived" ? "done" : state == "cancelled" ? "stopped" : reason);
        }

        static void Finish(string stop)
        {
            LastStop = stop;
            _running = false;
            HttpServerSystem.PushEvent("nav_done", DoneJson(stop));
        }

        // 事件里带原因、细节、原目标和实际目标,外面不用再查 /nav_recede_done
        static string DoneJson(string stop)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("{\"result\":\"").Append(HttpServerSystem.JsonEscPublic(stop ?? "stopped")).Append('"')
              .Append(",\"done\":").Append(stop == "done" ? "true" : "false")
              .Append(",\"detail\":\"").Append(HttpServerSystem.JsonEscPublic(LastDetail ?? "")).Append('"')
              .Append(",\"requested\":[").Append(_askX).Append(',').Append(_askY).Append(']')
              .Append(",\"goal\":[").Append(_goalX).Append(',').Append(_goalY).Append(']');
            // 撒旦守塔自己发的寻路一波里会被取代十几次,标上 by:dd2,agent 看到 stopped 不用管
            if (Dd2Defense.IsRunning)
                sb.Append(",\"by\":\"dd2\",\"note\":\"")
                  .Append(HttpServerSystem.JsonEscPublic("撒旦守塔内部的寻路(回站位/捡魔力/转边),被下一段取代或叫停是正常的,不用处理;守塔状态看 /dd2_status"))
                  .Append('"');
            return sb.Append('}').ToString();
        }

        // 氧气保护接管:只挂起,Active 留着,等它的人接着等。原地打转救满 MaxSaves 次才报 oxygen
        public static void SuspendForRescue()
        {
            if (_paused || _job == 0 || !_keepAfterRescue) return;
            _job = 0;
            Nav.Game.NavRunner.Cancel();
            var p = Main.LocalPlayer;
            int left = System.Math.Abs((int)(p.position.X / 16f) - _goalX) + System.Math.Abs(Nav.Game.NavSnapshot.FeetRowOf(p) - _goalY);
            if (left <= _closest - SaveProgress) { _closest = left; _saves = 0; }
            if (++_saves > MaxSaves)
            {
                LastDetail = $"水下换气 {MaxSaves} 次都没往前走,这条路要在水里待太久";
                Finish("oxygen");
                return;
            }
            _paused = true;
            _recallsAtPause = OxygenRescue.Recalls;
            DiagLog.Write($"[nav] 氧气保护接管,目标({_goalX},{_goalY})先暂停,第{_saves}次");
        }

        static void PauseWith(int gx, int gy, Mode mode, int boost)
        {
            if (!_paused) _recallsAtPause = OxygenRescue.Recalls;
            _paused = true;
            _mode = mode; _goalX = gx; _goalY = gy; _boost = boost;
            LastStop = null; LastDetail = ""; _running = true;
        }

        // 氧气保护调的:带人去最近能喘气的地方(nav2 会垫块,池底几秒就上岸)。false = 它走自己的老办法
        public static bool RescueToAir()
        {
            var p = Main.LocalPlayer;
            if (p == null || p.dead || !AgentNetwork.CanAutomate || Manual.On) return false;
            if (PoolClimb.Claim(p)) return true;
            int col = (int)(p.position.X / 16f), row = Nav.Game.NavSnapshot.FeetRowOf(p);
            var view = Nav.Game.NavSnapshot.Capture(col - AirSearchRadius, row - AirSearchRadius, col + AirSearchRadius, row + AirSearchRadius);
            var world = new Nav.Core.GridOverlay(view);
            var from = new Nav.Core.TilePos(col, row);
            var profile = Nav.Game.NavSnapshot.ProfileOf(p);
            // 水坑被岩石封死就挖去最近的干地
            var spot = Nav.Game.RoutePlanner.NearestAirStand(world, from, profile, AirSearchRadius)
                ?? Nav.Game.RoutePlanner.NearestDryStand(world, from, profile, AirSearchRadius);
            if (spot == null)
            {
                DiagLog.Write($"[nav] ({col},{row}) 附近找不到能喘气的站位");
                return false;
            }
            DiagLog.Write($"[nav] 上岸换气,去({spot.Value.X},{spot.Value.Y})");
            _airJob = Nav.Game.NavRunner.ReserveId();
            Nav.Game.NavRunner.Go(_airJob, new Nav.Core.StandAt(spot.Value), ignoreWater: true);
            return true;
        }

        public static bool RescueRunning() => _airJob != 0 || PoolClimb.IsRunning;

        // 氧气保护收手:接着走。被魔镜传走了就交回调用方
        static void ResumeIfBreathing()
        {
            if (OxygenRescue.State is "surfacing" or "emergency") return;
            _paused = false;
            if (OxygenRescue.State == "recalled" || OxygenRescue.Recalls != _recallsAtPause)
            {
                LastDetail = "水下快淹死,被魔镜传走了";
                Finish("oxygen");
                return;
            }
            DiagLog.Write($"[nav] 换完气,接着去({_goalX},{_goalY})");
            Dispatch(_goalX, _goalY, _mode, _boost);
        }

        // 挂起时人死了(在跑的那趟由 NavRunner.OnRespawn 报)
        public static void OnRespawn()
        {
            if (!_paused) return;
            _paused = false;
            LastDetail = "人死了,在出生点复活";
            Finish("died");
        }

        // 调用方叫停:坐塔那段一起停
        public static void Stop()
        {
            if (PylonRoute.IsRunning) PylonRoute.Stop("RecedingNav.Stop");
            StopSelf();
        }

        public static void StopSelf()
        {
            if (_paused)
            {
                if (Halting) return;
                _paused = false;
                Finish("stopped");
                return;
            }
            if (_job != 0)
            {
                int id = _job;
                _job = 0;
                // 停的正是打完特殊怪捡掉落时挂起的那趟:一起作废;别的只收自己这趟
                if (id == Nav.Game.NavRunner.SuspendedId) Nav.Game.NavRunner.CancelFromOutside("recede_stop");
                else Nav.Game.NavRunner.Cancel();
                Finish("stopped");
                return;
            }
            if (_running) Finish(LastStop ?? "stopped");
        }

        // 每帧:挂起的看能不能接着走;在跑的防 nav2 没回调就停了(那样 Active 永远是真,等它的流程全卡住)
        public static void Tick()
        {
            if (!_running) return;
            try
            {
                if (_paused) { ResumeIfBreathing(); return; }
                if (_job != 0 && !Nav.Game.NavRunner.IsActive && Nav.Game.NavRunner.SuspendedId != _job)
                {
                    _job = 0;
                    Finish("stopped");
                }
            }
            catch (System.Exception e)
            {
                DiagLog.Write($"[nav] RecedingNav.Tick 出错 {e}");
                Stop();
                LastStop = "exception";
            }
        }
    }
}
