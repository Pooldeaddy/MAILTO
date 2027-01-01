import asyncio, ssl, sys, time, os
from aiosmtpd.controller import Controller
from aiosmtpd.smtp import AuthResult, SMTP
out=sys.argv[1]; os.makedirs(out,exist_ok=True)
class H:
    async def handle_RCPT(self,server,session,envelope,address,opts):
        if address.startswith('rechazado'): return '550 No existe'
        envelope.rcpt_tos.append(address); return '250 OK'
    async def handle_DATA(self,server,session,envelope):
        n=str(time.time_ns())
        open(f'{out}/{n}.eml','wb').write(envelope.original_content)
        open(f'{out}/{n}.rcpt','w').write('\n'.join([envelope.mail_from]+envelope.rcpt_tos))
        return '250 OK'
def auth(server,session,envelope,mech,data):
    ok = getattr(data,'login',b'')==b'demouser' and data.password==b'demopass'
    return AuthResult(success=ok, handled=ok)
ctx=ssl.create_default_context(ssl.Purpose.CLIENT_AUTH); ctx.load_cert_chain('cert.pem','key.pem')
c=Controller(H(),hostname='127.0.0.1',port=11587,tls_context=ctx,require_starttls=True,authenticator=auth,auth_required=True)
c.start(); print('smtp listo',flush=True)
asyncio.new_event_loop().run_forever()
