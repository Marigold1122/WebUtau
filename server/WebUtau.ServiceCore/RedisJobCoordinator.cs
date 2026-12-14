using StackExchange.Redis;
using System.Text.Json;

namespace WebUtau.ServiceCore;

public record QueueClaim(string JobId, string OwnerId, string Lease);
public record QueueRejection(string Code, int RetryAfterSeconds);

public sealed class RedisJobCoordinator(ServiceRuntimeOptions options) : IDisposable {
    private readonly object sync = new();
    private ConnectionMultiplexer? connection;
    private ConnectionMultiplexer redis {
        get {
            lock (sync) return connection ??= ConnectionMultiplexer.Connect(options.RedisConnectionString);
        }
    }
    private IDatabase Db => redis.GetDatabase();
    public void Dispose() => connection?.Dispose();
    public Task PingAsync() => Db.PingAsync();
    private const string Root = "webutau:";
    private static RedisChannel Events(string id) => RedisChannel.Literal(Root + "events:" + id);
    public Task<ChannelMessageQueue> SubscribeAsync(string id) => redis.GetSubscriber().SubscribeAsync(Events(id));
    public Task PublishAsync(InternetJobRecord job) {
        var type = job.Active ? "progress" : job.Status is "completed" or "cancelled" ? job.Status : "failed";
        return redis.GetSubscriber().PublishAsync(Events(job.JobId), JsonSerializer.Serialize(new {
            type, revision = job.Revision, status = job.Status, progress = job.Progress
        }));
    }

    public async Task HeartbeatAsync(PublishedVoicebank[] singers) {
        await Db.ScriptEvaluateAsync("""
            redis.call('set',KEYS[1],ARGV[1],'EX',30)
            redis.call('set',KEYS[2],'1','EX',30)
            redis.call('sadd',KEYS[3],ARGV[2])
            """, [Root+"worker:vb:"+options.WorkerId,Root+"worker:hb:"+options.WorkerId,Root+"workers"],
            [JsonSerializer.Serialize(singers),options.WorkerId]);
    }
    public Task WithdrawAsync() => Db.KeyDeleteAsync(new RedisKey[] {
        Root+"worker:hb:"+options.WorkerId, Root+"worker:vb:"+options.WorkerId });
    public async Task<bool> HasHealthyWorkerAsync() {
        foreach (var worker in await Db.SetMembersAsync(Root+"workers"))
            if (await Db.KeyExistsAsync(Root+"worker:hb:"+worker)) return true;
        return false;
    }
    public async Task<PublishedVoicebank[]> VoicebanksAsync() {
        var keys = (await Db.SetMembersAsync(Root+"workers"))
            .Select(w => (RedisKey)(Root+"worker:vb:"+w)).ToArray();
        if (keys.Length == 0) return [];
        var lists = await Db.StringGetAsync(keys);
        return MergeVoicebanks(options,lists.Where(x => !x.IsNull)
            .SelectMany(x => JsonSerializer.Deserialize<PublishedVoicebank[]>(x.ToString())!));
    }

    public static PublishedVoicebank[] MergeVoicebanks(ServiceRuntimeOptions options, IEnumerable<PublishedVoicebank> banks) =>
        banks.Where(v => options.Allows(v.Id) && v.SingerType == "DiffSinger")
            .DistinctBy(v => v.Id).OrderBy(v => v.Id,StringComparer.Ordinal).ToArray();

    // 队列列表决定实际优先级，有序集合记录全局入队次序。脚本内同时更新游客占用。
    private const string QueueState = """
        local p='webutau:'
        local waiting=p..'waiting'
        local active=p..'active'
        local owners=p..'owners'
        local routes=p..'routes'
        local leases=p..'leases'
        local commands=p..'commands'
        local edit=p..'q:edit'
        local synth=p..'q:synth'
        local now=tonumber(redis.call('time')[1])
        local function count(owner,kind)
          return redis.call('scard',p..kind..owner)
        end
        local function push(id,owner,q)
          redis.call('hset',owners,id,owner)
          redis.call('hset',routes,id,q)
          redis.call('sadd',p..'queued:'..owner,id)
          redis.call('zadd',waiting,redis.call('incr',p..'seq'),id)
          redis.call('rpush',q,id)
        end
        local function remove(id,keepCommand)
          local owner=redis.call('hget',owners,id)
          if not owner then return end
          local q=redis.call('hget',routes,id)
          if q then redis.call('lrem',q,0,id) end
          redis.call('srem',p..'queued:'..owner,id)
          redis.call('srem',p..'running:'..owner,id)
          redis.call('zrem',waiting,id)
          redis.call('zrem',active,id)
          redis.call('hdel',leases,id)
          if not keepCommand then redis.call('hdel',commands,id) end
          redis.call('hdel',routes,id)
          redis.call('hdel',owners,id)
        end

        """;

    public async Task<QueueRejection?> EnqueueAsync(InternetJobRecord job) {
        var result = await Db.ScriptEvaluateAsync(QueueState + """
            local id,owner,worker=ARGV[1],ARGV[2],ARGV[3]
            if redis.call('hexists',owners,id)==1 then return 'job_busy' end
            if count(owner,'running:')>=tonumber(ARGV[4]) then return 'guest_active_limit' end
            if count(owner,'queued:')>=tonumber(ARGV[5]) then return 'guest_queue_full' end
            if redis.call('zcard',waiting)>=tonumber(ARGV[6]) then return 'queue_full' end
            local q=synth
            if ARGV[7]=='1' then
              q=edit
              if worker~='' and redis.call('exists',p..'worker:hb:'..worker)==1 then q=p..'q:worker:'..worker end
            end
            if ARGV[7]=='1' then redis.call('hset',commands,id,ARGV[8]) end
            push(id,owner,q)
            return ''
            """, values: [job.JobId, job.OwnerId, job.WorkerId ?? "", options.MaxActiveJobsPerGuest,
                options.MaxQueuedJobsPerGuest, options.MaxGlobalQueuedJobs, job.Pending == null ? "0" : "1",
                job.Pending?.CommandId.ToString() ?? ""]);
        return result.ToString() == "" ? null : new(result.ToString(), options.EstimatedSecondsPerJob);
    }

    public Task DropWaitingEditAsync(JobCommandRecord command) => Db.ScriptEvaluateAsync(QueueState + """
        if redis.call('hexists',leases,ARGV[1])==0 and redis.call('hget',commands,ARGV[1])==ARGV[2] then
          remove(ARGV[1])
        end
        """, values: [command.JobId,command.CommandId.ToString()]);

    public Task RequeueAsync(QueueClaim claim, bool editing) => Db.ScriptEvaluateAsync(QueueState + """
        if redis.call('hget',leases,ARGV[1])==ARGV[2] then
          remove(ARGV[1],true)
          push(ARGV[1],ARGV[3],ARGV[4]=='1' and edit or synth)
        end
        """, values: [claim.JobId,claim.Lease,claim.OwnerId,editing ? "1" : "0"]);

    public async Task<long?> GetQueuePositionAsync(string id) => await Db.SortedSetRankAsync(Root+"waiting", id) + 1;

    public async Task<QueueClaim?> TakeAsync() {
        var lease = Guid.NewGuid().ToString("N");
        var result = await Db.ScriptEvaluateAsync(QueueState + """
            -- 进程崩溃后回收租约，失去心跳的亲和队列降级到全局编辑队列。
            for _,id in ipairs(redis.call('zrangebyscore',active,'-inf',now)) do
              local owner=redis.call('hget',owners,id)
              remove(id,true)
              if owner then push(id,owner,edit) end
            end
            for _,worker in ipairs(redis.call('smembers',p..'workers')) do
              if redis.call('exists',p..'worker:hb:'..worker)==0 then
                local q=p..'q:worker:'..worker
                for _,id in ipairs(redis.call('lrange',q,0,-1)) do
                  redis.call('hset',routes,id,edit)
                  redis.call('rpush',edit,id)
                end
                redis.call('del',q)
                redis.call('srem',p..'workers',worker)
              end
            end
            for _,q in ipairs({p..'q:worker:'..ARGV[1],edit,synth}) do
              for _,id in ipairs(redis.call('lrange',q,0,-1)) do
                local owner=redis.call('hget',owners,id)
                if count(owner,'running:')<tonumber(ARGV[3]) then
                  remove(id,true)
                  redis.call('hset',owners,id,owner)
                  redis.call('sadd',p..'running:'..owner,id)
                  redis.call('hset',leases,id,ARGV[2])
                  redis.call('zadd',active,now+45,id)
                  return {id,owner}
                end
              end
            end
            return nil
            """, values: [options.WorkerId, lease, options.MaxActiveJobsPerGuest]);
        if (result.IsNull) return null;
        var pair = (RedisResult[])result!;
        return new(pair![0].ToString(), pair[1].ToString(), lease);
    }

    public async Task<bool> RenewAsync(QueueClaim claim) => (long)await Db.ScriptEvaluateAsync(QueueState + """
        if redis.call('hget',leases,ARGV[1])~=ARGV[2] then return 0 end
        redis.call('zadd',active,now+45,ARGV[1])
        return 1
        """, values: [claim.JobId,claim.Lease]) == 1;
    public Task ReleaseAsync(QueueClaim claim) => Db.ScriptEvaluateAsync(QueueState + """
        if redis.call('hget',leases,ARGV[1])==ARGV[2] then remove(ARGV[1]) end
        """, values: [claim.JobId,claim.Lease]);
    public Task CancelAsync(string id) => Db.ScriptEvaluateAsync(QueueState + """
        redis.call('set',p..'cancel:'..ARGV[1],'1','EX',3600)
        if redis.call('hexists',leases,ARGV[1])==0 then remove(ARGV[1]) end
        """, values: [id]);
    public Task<bool> CancelledAsync(string id) => Db.KeyExistsAsync(Root+"cancel:"+id);
    public Task PrioritizeAsync(string id, int index) => Db.StringSetAsync(Root+"priority:"+id,index,TimeSpan.FromMinutes(2));
    public async Task<int?> PriorityAsync(string id) => (int?)await Db.StringGetDeleteAsync(Root+"priority:"+id);

    public static string Day => DateTimeOffset.UtcNow.AddHours(8).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
    private static string IpKey(string ip, string day) => $"{Root}ai:ip:{day}:{ip}";
    private async Task<int> ConsumeAsync(string key, int limit) => (int)await Db.ScriptEvaluateAsync("""
        if tonumber(redis.call('get',KEYS[1]) or '0')>=tonumber(ARGV[1]) then return -1 end
        local n=redis.call('incr',KEYS[1])
        redis.call('expire',KEYS[1],172800)
        return n
        """, [key], [limit]);
    public async Task<bool> SpendGlobalAsync() => await ConsumeAsync(Root+"ai:global:"+Day,options.LyricAIDailyGlobalBudgetCalls)>0;
    public Task<int> ConsumeIpAsync(string ip, string day, int limit) => ConsumeAsync(IpKey(ip,day),limit);
    public async Task<int> PeekIpAsync(string ip, string day) => (int?)await Db.StringGetAsync(IpKey(ip,day)) ?? 0;
    public async Task<int> RefundIpAsync(string ip, string day) => (int)await Db.ScriptEvaluateAsync("""
        if tonumber(redis.call('get',KEYS[1]) or '0')>0 then return redis.call('decr',KEYS[1]) end
        return 0
        """, [IpKey(ip,day)]);
}
