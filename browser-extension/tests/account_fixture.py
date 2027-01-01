"""旧功能测试只使用合成账号，拦截后台的账号请求，独立联调见 test-account.py。"""
OWNER = '00000000-0000-4000-b000-000000000001'

def rule_key(site):
    return 'ftVideoAuto.' + OWNER + '.' + site

def sign_in(context, worker):
    # 即使测试里的 service worker 重新启动，也绝不向官网发出请求。
    context.route('https://ftranslation.cn/**', lambda route: route.abort())
    assert worker.evaluate("""async owner => {
      const base = 'https://ftranslation.cn';
      const account = {id:owner,email:'test@example.test',plan:'free',displayName:''};
      const usage = {quotaMonthlyChars:10000,usedMonthlyChars:0,remainingMonthlyChars:10000,
                     quotaDailyChars:2000,usedDailyChars:0,remainingDailyChars:2000,periodStart:'2027-01-01'};
      const auth = {account,usage,accessToken:'test-only-access',refreshToken:'test-only-refresh',expiresInSeconds:7200};
      const original = globalThis.fetch;
      globalThis.fetch = async (input,init) => {
        const url = new URL(input?.url ?? input);
        if(url.origin !== base) return original(input,init);
        const path = url.pathname;
        if(['/api/v1/auth/login','/api/v1/auth/refresh'].includes(path))return Response.json(auth);
        if(['/api/v1/auth/logout','/api/v1/account/heartbeat'].includes(path))return new Response(null,{status:204});
        if(path==='/api/v1/account/me')return Response.json(account);
        if(path==='/api/v1/account/usage')return Response.json(usage);
        if(path==='/v1/chat/completions' && globalThis.fixtureTranslation)
          return Response.json(await globalThis.fixtureTranslation(JSON.parse(init.body)));
        throw Error('Unexpected account endpoint');
      };
      globalThis.fixtureLogin = async (id=owner) => {
        account.id=id;
        return (await FTAccount.accountMessage({
          op:'login',email:account.email,password:crypto.randomUUID(),remember:false,statistics:false},true)).ok;
      };
      globalThis.fixtureLogout = () => FTAccount.accountMessage({op:'logout',generation:FTAccount.generation()},true);
      return await fixtureLogin();
    }""", OWNER)
